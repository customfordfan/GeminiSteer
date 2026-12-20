// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.Sections;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Contour;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.GeoJson;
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
/// Phase 10c ("Field trials — Multi-pass turns, headlands &amp; contour validation")
/// full working-day integration suite. Drives the real <see cref="GpsPipelineService"/>,
/// <see cref="UTurnStep"/>, <see cref="HeadlandStep"/>, <see cref="ContourStep"/>,
/// <see cref="SectionControlService"/>, <see cref="ImplementReceiverService"/>,
/// <see cref="PassiveImplementSteerService"/>, <see cref="AutoSteerService"/>,
/// <see cref="FieldService"/>, <see cref="ConfigurationService"/>,
/// <see cref="GeoJsonFieldService"/>, and <see cref="PassiveSteerNmeaReplayAnalyzer"/>
/// with real <c>$PAOGI</c> NMEA datagrams.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase10cWorkingDayMultiPassTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed5MphMs = 2.2352;    // 5.0 mph
    private const double Speed8MphMs = 3.57632;   // 8.0 mph
    private const double Speed10MphMs = 4.4704;   // 10.0 mph
    private const double TwoInchesM = 0.0508;     // 2.0 in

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

    private sealed class WorkingDayRig : IDisposable
    {
        private readonly bool _ownsTempRoot;
        public string TempRoot { get; }
        public string FieldsDir { get; }
        public ConfigurationStore Store { get; }
        public ConfigurationService ConfigService { get; }
        public FieldService FieldService { get; }
        public GpsService GpsService { get; }
        public CapturingUdpService Udp { get; }
        public SpyTrackGuidanceService SpyTrackGuidance { get; }
        public ToolPositionService ToolPosition { get; }
        public CoverageMapService Coverage { get; }
        public SectionControlService SectionControl { get; }
        public AutoSteerService AutoSteer { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public YouTurnCreationService YouTurnCreation { get; }
        public PipelineIntents Intents { get; }
        public GpsPipelineService Pipeline { get; }
        public LocalPlane Plane { get; }
        public TestClock TestClock { get; } = new();
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];
        public bool SyncSectionUpdates { get; set; }
        public bool PaintSectionsOnUpdate { get; set; }

        public WorkingDayRig(
            ImplementLinkageType linkage,
            bool passiveSteerEnabled = true,
            bool dedicatedRoll = true,
            int tractorHz = 20,
            int implHz = 20,
            double uTurnRadius = 10.0,
            double toolWidth = 8.0,
            string? existingTempRoot = null)
        {
            _ownsTempRoot = existingTempRoot == null;
            TempRoot = existingTempRoot ?? Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase10c_" + Guid.NewGuid().ToString("N"));
            FieldsDir = Path.Combine(TempRoot, "Fields");
            string vehiclesDir = Path.Combine(TempRoot, "Vehicles");
            string toolsDir = Path.Combine(TempRoot, "Tools");
            string pairingsDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(FieldsDir);
            Directory.CreateDirectory(vehiclesDir);
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(pairingsDir);

            Clock.Set(TestClock);

            Store = new ConfigurationStore();
            ConfigurationStore.SetInstance(Store);
            ConfigureRig(Store, linkage, passiveSteerEnabled, dedicatedRoll, tractorHz, implHz, uTurnRadius, toolWidth);

            var vehicleProfiles = new TestVehicleProfileService(vehiclesDir);
            var toolProfiles = new TestToolProfileService(toolsDir);
            var pairingProfiles = new ImplementPairingProfileService(pairingsDir);
            var settingsSvc = Substitute.For<ISettingsService>();
            settingsSvc.Settings.Returns(new AppSettings
            {
                FieldsDirectory = FieldsDir,
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port,
                ImplementGpsUpdateRate = implHz,
                GpsUpdateRate = tractorHz
            });
            settingsSvc.GetSettingsFilePath().Returns(Path.Combine(TempRoot, "appsettings.json"));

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
            SectionControl.SetFieldContext(new SectionFieldContext(
                Boundary: null,
                HeadlandLine: null,
                HasActiveField: true,
                IsHeadlandOn: false));

            AutoSteer = new AutoSteerService(SpyTrackGuidance, Udp.Mock, GpsService, Store);
            AutoSteer.SetToolPositionService(ToolPosition);
            AutoSteer.Start();

            ImplementReceiver = new ImplementReceiverService(Store, NullLogger<ImplementReceiverService>.Instance);
            PassiveSteer = new PassiveImplementSteerService(
                Store,
                ConfigService,
                FieldService,
                ImplementReceiver,
                AutoSteer,
                NullLogger<PassiveImplementSteerService>.Instance);
            PassiveSteer.Start();

            var headingFusion = new GpsHeadingFusionService(Store);
            var audio = Substitute.For<IAudioService>();
            YouTurnCreation = new YouTurnCreationService(
                NullLogger<YouTurnCreationService>.Instance,
                new PolygonOffsetService(),
                Store);
            var youTurnStateMachine = new YouTurnStateMachine(
                YouTurnCreation,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Store),
                NullLogger<YouTurnStateMachine>.Instance,
                Store);

            var posEstimator = new PositionEstimator();
            Intents = new PipelineIntents();
            Pipeline = new GpsPipelineService(
                GpsService,
                ToolPosition,
                SpyTrackGuidance,
                SectionControl,
                Coverage,
                AutoSteer,
                new YouTurnGuidanceService(),
                youTurnStateMachine,
                audio,
                Intents,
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

        public void SetPainting(bool on)
        {
            if (on)
            {
                SectionControl.MasterState = SectionMasterState.Manual;
                SectionControl.SetAllSections(AgOpenWeb.Services.Interfaces.SectionButtonState.On);
            }
            else
            {
                SectionControl.SetAllSections(AgOpenWeb.Services.Interfaces.SectionButtonState.Off);
                SectionControl.MasterState = SectionMasterState.Off;
            }

            var tp = new Vec3(0, 0, 0);
            for (int i = 0; i < 20; i++)
            {
                SectionControl.Update(tp, 0, 0, 5.0);
            }
            PaintSectionsOnUpdate = on;
        }

        public void Engage()
        {
            AutoSteer.Engage();
            Pipeline.SetAutoSteerEngaged(true);
        }

        public void Disengage()
        {
            AutoSteer.Disengage();
            Pipeline.SetAutoSteerEngaged(false);
        }

        public void Dispose()
        {
            Pipeline.Stop();
            PassiveSteer.Dispose();
            ImplementReceiver.Dispose();
            AutoSteer.Stop();
            GpsService.Stop();
            Clock.Reset();
            if (_ownsTempRoot)
            {
                TryDeleteDirectory(TempRoot);
            }
        }
    }

    private static void ConfigureRig(
        ConfigurationStore store,
        ImplementLinkageType linkage,
        bool passiveSteerEnabled = true,
        bool dedicatedRoll = true,
        int tractorHz = 20,
        int implHz = 20,
        double uTurnRadius = 10.0,
        double toolWidth = 8.0)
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
        store.Connections.GpsUpdateRate = tractorHz;
        store.Connections.ImplementGpsUpdateRate = implHz;
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
        store.Connections.MinFixQuality = 4;

        store.Tool.Width = toolWidth;
        store.NumSections = 1;
        store.Tool.SetSectionWidth(0, toolWidth * 100.0);
        store.Tool.Overlap = 0.0;
        store.Tool.Offset = 0.0;
        store.Tool.IsPassiveSteerEnabled = passiveSteerEnabled;
        store.Tool.HasDedicatedImplementRoll = dedicatedRoll;
        store.Tool.ImplementAntennaHeight = 2.00;
        store.Tool.ImplementAntennaBehindAxle = 0.0;
        store.Tool.ImplementAntennaOffset = 0.0;
        store.Tool.MaxWorkingPointErrorM = 1.50;
        store.Tool.MaxArticulationAngleDeg = 55.0;

        store.Guidance.UTurnRadius = uTurnRadius;
        store.Guidance.UTurnDistanceFromBoundary = 1.0;
        store.Guidance.UTurnExtension = 22.0;
        store.Guidance.UTurnStyle = (int)YouTurnType.SagittaStyle;

        store.AutoSteer.MaxSteerSpeed = 25.0;
        store.Machine.HydraulicLiftEnabled = true;
        store.Machine.LookAhead = 0.0;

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

    // =========================================================================
    // 1. MULTI-PASS AB LINE WITH AUTOMATIC HEADLAND U-TURNS & LIFT (8° HILL)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void WorkingDay_MultiPassABLine_AutomaticHeadlandUTurns_8DegSideHill_AllLinkages(
        ImplementLinkageType linkage)
    {
        double uTurnRadius = linkage == ImplementLinkageType.TowBetweenTractor ? 12.0 : 10.0;
        using var rig = new WorkingDayRig(linkage, tractorHz: 20, implHz: 20, uTurnRadius: uTurnRadius, toolWidth: 8.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var (boundary, headland) = BuildRectangularFieldWithHeadland(-40.0, 180.0, -30.0, 230.0, 24.0);
        rig.Pipeline.SetBoundary(boundary);
        rig.Pipeline.SetHeadlandLine(headland);
        rig.Pipeline.SetHeadlandOn(true);
        rig.Pipeline.SetYouTurnConfig(uTurnSkipRows: 0, isSkipWorkedMode: false, headlandCalculatedWidth: 24.0, headlandDistance: 24.0);
        rig.Pipeline.SetYouTurnEnabled(true);

        // Default NoPassOffset = false -> Pass 0 at E=4.0, Pass 1 at E=12.0, Pass 2 at E=20.0
        var abTrack = TrackModel.FromABLine("FieldAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 200.0, 0.0));
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);
        rig.Engage();

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(4.0, 25.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        bool record = linkage == ImplementLinkageType.Trailing;
        var mergedLines = new List<string>();
        if (record)
        {
            mergedLines.Add("# nmea-capture synthetic --include-dest-port ports=9999,2222");
        }

        var passSamples = new Dictionary<int, List<(double E, double N)>>
        {
            [0] = new(),
            [1] = new(),
            [2] = new()
        };
        var passErrors = new Dictionary<int, List<double>>
        {
            [0] = new(),
            [1] = new(),
            [2] = new()
        };

        var turnErrors = new List<double>();
        int turnsCompleted = 0;
        bool sawLiftRaised = false;
        bool sawLiftLowered = false;
        bool wasInTurn = false;
        double cmdSteer = 0.0;
        double simSec = 0.0;
        int ticksOnPass2 = 0;
        double ticksAfterPass2Turn = 0.0;
        double passStartSec = 0.0;
        int lastPassNumber = 0;
        const double dt = 0.05;
        const int maxTicks = 5000; // 250 s max safety cap
        long baseEpochMs = 1_700_100_000_000L;
        int startTodMs = 8 * 3_600_000;

        bool disengaged = false;
        string? disengageReason = null;

        for (int tick = 0; tick < maxTicks; tick++)
        {
            bool inTurn = rig.Pipeline.YouTurnWorking.IsTriggered;
            bool inHeadlandNow = rig.Results.Count > 0 && rig.LastResult.HydLiftState == 2;
            double speedMs = (inTurn || inHeadlandNow) ? Speed5MphMs : Speed10MphMs;

            for (int s = 0; s < 5; s++)
            {
                var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                chain.Step(dt / 5.0, cmdSteer, speedMs, tSlope, iSlope);
            }

            simSec = (tick + 1) * dt;
            rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
            int todMs = (startTodMs + (int)Math.Round(simSec * 1000.0)) % 86_400_000;

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            byte[] iBytes = BuildPaogiBytes(rig.Plane, imf!.Value, todMs);
            byte[] tBytes = BuildPaogiBytes(rig.Plane, tf, todMs);

            rig.ImplementReceiver.ProcessGpsDatagram(iBytes, GpsSource.Gps2);
            rig.AutoSteer.ProcessGpsDatagram(tBytes, GpsSource.ModulePort);

            if (record)
            {
                string iEsc = EscapePayload(Encoding.ASCII.GetString(iBytes));
                string tEsc = EscapePayload(Encoding.ASCII.GetString(tBytes));
                mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{simSec:F4}\t192.168.5.126:5000->2222\t{iEsc}"));
                mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{simSec:F4}\t192.168.5.126:5000->9999\t{tEsc}"));
            }

            var res = rig.LastResult;
            if (!res.IsAutoSteerEngaged || res.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                disengageReason = res.DisengageReason;
                break;
            }

            if (res.HydLiftState == 2) sawLiftRaised = true;
            if (res.HydLiftState == 1) sawLiftLowered = true;

            int curPass = res.Guidance?.HowManyPathsAway ?? lastPassNumber;
            int absPass = Math.Abs(curPass);
            bool executingTurn = res.YouTurn?.IsTriggered == true;
            if (res.YouTurn?.JustCompleted == true || (wasInTurn && !executingTurn))
            {
                turnsCompleted++;
                passStartSec = simSec;
            }
            if (curPass != lastPassNumber)
            {
                lastPassNumber = curPass;
                passStartSec = simSec;
            }
            wasInTurn = executingTurn;

            if (executingTurn)
            {
                turnErrors.Add(Math.Abs(rig.PassiveSteer.LastMpcResult.CurrentWorkingPointErrorM));
            }
            else if (absPass is >= 0 and <= 2 && res.HydLiftState == 1)
            {
                double settleReq = absPass == 0 ? 8.0 : 12.0;
                if (simSec - passStartSec >= settleReq)
                {
                    var snap = rig.PassiveSteer.CurrentEstimatorSnapshot;
                    if (snap.IsValid)
                    {
                        passSamples[absPass].Add((snap.WorkingPointE, snap.WorkingPointN));
                    }
                    passErrors[absPass].Add(Math.Abs(rig.PassiveSteer.LastMpcResult.CurrentWorkingPointErrorM));
                }

                if (absPass == 2)
                {
                    ticksOnPass2++;
                    ticksAfterPass2Turn += dt;
                    if (chain.State.TractorN >= 145.0 || ticksAfterPass2Turn >= 30.0)
                    {
                        break;
                    }
                }
            }

            cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
        }

        double turnPeakM = turnErrors.Count > 0 ? turnErrors.Max() : double.NaN;
        double p95Pass0 = Percentile(passErrors[0], 0.95);
        double p95Pass1 = Percentile(passErrors[1], 0.95);
        double p95Pass2 = Percentile(passErrors[2], 0.95);
        double guess01 = ComputeGuessRowP95(passSamples[0], passSamples[1], 8.0);
        double guess12 = ComputeGuessRowP95(passSamples[1], passSamples[2], 8.0);

        TestContext.Out.WriteLine(
            $"[{linkage}] turns={turnsCompleted}, pass={lastPassNumber}, " +
            $"passP95=({p95Pass0 * 100:F2}, {p95Pass1 * 100:F2}, {p95Pass2 * 100:F2}) cm, " +
            $"turnPeak={turnPeakM * 100:F2} cm, guess01={guess01 * 100:F2} cm, guess12={guess12 * 100:F2} cm, " +
            $"lift(low={sawLiftLowered}, high={sawLiftRaised}), ticksP2={ticksOnPass2}");

        Assert.Multiple(() =>
        {
            Assert.That(disengaged, Is.False, $"[{linkage}] Disengaged unexpectedly: {disengageReason}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero, "Zero fallback to tractor-only guidance");
            Assert.That(sawLiftLowered, Is.True, "Hydraulic lift must lower inside work area");
            Assert.That(sawLiftRaised, Is.True, "Hydraulic lift must raise in headland");
            Assert.That(turnsCompleted, Is.GreaterThanOrEqualTo(2), "Expected at least 2 automatic headland U-turns");
            Assert.That(Math.Abs(lastPassNumber), Is.GreaterThanOrEqualTo(2), "Expected automatic turns to advance at least 2 passes");
            Assert.That(turnErrors.Count, Is.GreaterThan(20), "Expected recorded samples along U-turns");
            Assert.That(turnPeakM, Is.LessThanOrEqualTo(0.200), $"Turn peak {turnPeakM * 100:F2} cm > 20 cm");
            Assert.That(passErrors[0].Count, Is.GreaterThan(20));
            Assert.That(passErrors[1].Count, Is.GreaterThan(20));
            Assert.That(passErrors[2].Count, Is.GreaterThan(20));
            Assert.That(p95Pass0, Is.LessThanOrEqualTo(0.050), $"Pass 0 P95 {p95Pass0 * 100:F2} cm > 5 cm");
            Assert.That(p95Pass1, Is.LessThanOrEqualTo(0.050), $"Pass 1 P95 {p95Pass1 * 100:F2} cm > 5 cm");
            Assert.That(p95Pass2, Is.LessThanOrEqualTo(0.050), $"Pass 2 P95 {p95Pass2 * 100:F2} cm > 5 cm");
            Assert.That(guess01, Is.LessThanOrEqualTo(TwoInchesM), $"Guess-row 0/1 {guess01 * 100:F2} cm > 2 in");
            Assert.That(guess12, Is.LessThanOrEqualTo(TwoInchesM), $"Guess-row 1/2 {guess12 * 100:F2} cm > 2 in");
        });

        if (record)
        {
            var replayOpts = new PassiveSteerReplayOptions
            {
                ConfigureRig = s => ConfigureRig(s, linkage, true, true, 20, 20, uTurnRadius: uTurnRadius, toolWidth: 8.0),
                Track = abTrack,
                PassNumber = 0,
                TerrainSurface = terrain,
                LocalPlane = rig.Plane,
                Boundary = boundary,
                HeadlandLine = headland,
                HeadlandEnabled = true,
                YouTurnEnabled = true,
                UTurnSkipRows = 0,
                HeadlandCalculatedWidth = 24.0,
                HeadlandDistance = 24.0,
                EngageAutoSteer = true,
                ImplementDestinationPort = 2222
            };
            var datagrams = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(mergedLines);
            var r1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(datagrams, replayOpts);
            var r2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(datagrams, replayOpts);

            Assert.Multiple(() =>
            {
                Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(r1, r2, out var diff), Is.True, diff);
                Assert.That(r1.UnexplainedDisengageCount, Is.Zero);
                Assert.That(r1.TractorFallbackCalls, Is.Zero);
                Assert.That(r1.Disengages, Is.Empty);
                Assert.That(r1.SolverTiming.MeanSolveTimeMs, Is.LessThan(2.0));
                Assert.That(r1.SolverTiming.LineSolves, Is.GreaterThan(0));
                Assert.That(r1.SolverTiming.TurnSolves, Is.GreaterThan(0));
            });
        }
    }

    // =========================================================================
    // 2. TERRACE CURVE (R=40m) MULTI-PASS WITH HEADLAND & U-TURN (8° HILL)
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void WorkingDay_TerraceCurve_MultiPassWithHeadlandAndUTurn_8DegSideHill(ImplementLinkageType linkage)
    {
        double uTurnRadius = linkage == ImplementLinkageType.TowBetweenTractor ? 12.0 : 10.0;
        using var rig = new WorkingDayRig(linkage, tractorHz: 20, implHz: 20, uTurnRadius: uTurnRadius, toolWidth: 8.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var (curve, _) = BuildTerraceCurveTrack(leadInM: 55.0, radiusM: 40.0, arcAngleDeg: 55.0, leadOutM: 55.0);
        var endPt = curve.Points[^1];
        double minE = Math.Min(curve.Points.Min(p => p.Easting), -35.0) - 45.0;
        double maxE = Math.Max(curve.Points.Max(p => p.Easting), 60.0) + 55.0;
        double minN = curve.Points.Min(p => p.Northing) - 30.0;
        double maxN = endPt.Northing + 30.0;
        var (boundary, headland) = BuildRectangularFieldWithHeadland(minE, maxE, minN, maxN, 24.0);

        rig.Pipeline.SetBoundary(boundary);
        rig.Pipeline.SetHeadlandLine(headland);
        rig.Pipeline.SetHeadlandOn(true);
        rig.Pipeline.SetYouTurnConfig(0, false, 24.0, 24.0);
        rig.Pipeline.SetYouTurnEnabled(true);
        rig.Pipeline.SetActiveTrack(curve, passNumber: 0, nudgeOffset: 0.0);
        rig.Engage();

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        var pass0Errors = new List<double>();
        var pass1Errors = new List<double>();
        var turnErrors = new List<double>();
        bool sawTurn = false;
        bool turnCompleted = false;
        bool sawLiftRaised = false;
        bool sawLiftLowered = false;
        bool wasInTurn = false;
        double pass1StartSec = 0.0;
        double cmdSteer = 0.0;
        const double dt = 0.05;
        long baseEpochMs = 1_700_200_000_000L;
        int startTodMs = 9 * 3_600_000;
        bool disengaged = false;
        string? disengageReason = null;

        for (int tick = 0; tick < 3600; tick++)
        {
            double simSec = (tick + 1) * dt;
            bool inTurn = rig.Pipeline.YouTurnWorking.IsTriggered;
            bool inHeadlandNow = rig.Results.Count > 0 && rig.LastResult.HydLiftState == 2;
            double speedMs = (inTurn || inHeadlandNow) ? Speed5MphMs : Speed8MphMs;

            for (int s = 0; s < 5; s++)
            {
                var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                chain.Step(dt / 5.0, cmdSteer, speedMs, tSlope, iSlope);
            }

            rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
            int todMs = (startTodMs + (int)Math.Round(simSec * 1000.0)) % 86_400_000;

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
            rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

            var res = rig.LastResult;
            if (!res.IsAutoSteerEngaged || res.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                disengageReason = res.DisengageReason;
                break;
            }

            if (res.HydLiftState == 2) sawLiftRaised = true;
            if (res.HydLiftState == 1) sawLiftLowered = true;

            bool executingTurn = res.YouTurn?.IsTriggered == true;
            if (executingTurn) sawTurn = true;
            if (res.YouTurn?.JustCompleted == true || (wasInTurn && !executingTurn))
            {
                turnCompleted = true;
                pass1StartSec = simSec;
            }
            wasInTurn = executingTurn;

            double absErr = Math.Abs(rig.PassiveSteer.LastMpcResult.CurrentWorkingPointErrorM);
            if (executingTurn)
            {
                turnErrors.Add(absErr);
            }
            else if (!turnCompleted && res.HydLiftState == 1 && simSec >= 10.0)
            {
                pass0Errors.Add(absErr);
            }
            else if (turnCompleted && res.HydLiftState == 1 && simSec - pass1StartSec >= 14.0)
            {
                pass1Errors.Add(absErr);
                if (simSec - pass1StartSec >= 32.0)
                {
                    break;
                }
            }

            cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
        }

        double p95Pass0 = Percentile(pass0Errors, 0.95);
        double p95Pass1 = Percentile(pass1Errors, 0.95);
        double turnPeak = turnErrors.Count > 0 ? turnErrors.Max() : double.NaN;
        TestContext.Out.WriteLine(
            $"[{linkage}] Curve Pass0 P95={p95Pass0 * 100:F2} cm, TurnPeak={turnPeak * 100:F2} cm, " +
            $"Pass1 P95={p95Pass1 * 100:F2} cm, lift(low={sawLiftLowered}, high={sawLiftRaised})");

        Assert.Multiple(() =>
        {
            Assert.That(disengaged, Is.False, $"[{linkage}] Disengaged unexpectedly: {disengageReason}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero);
            Assert.That(sawTurn, Is.True, "Expected headland U-turn to trigger on curve");
            Assert.That(turnCompleted, Is.True, "Expected headland U-turn to complete onto Pass 1");
            Assert.That(sawLiftLowered, Is.True);
            Assert.That(sawLiftRaised, Is.True);
            Assert.That(p95Pass0, Is.LessThanOrEqualTo(0.100), $"Pass 0 curve P95 {p95Pass0 * 100:F2} cm > 10 cm");
            Assert.That(turnPeak, Is.LessThanOrEqualTo(0.200), $"Turn peak {turnPeak * 100:F2} cm > 20 cm");
            Assert.That(p95Pass1, Is.LessThanOrEqualTo(0.100), $"Pass 1 curve P95 {p95Pass1 * 100:F2} cm > 10 cm");
        });
    }

    // =========================================================================
    // 3. FENCE-BESIDE-HEADLAND S-TURN RESCUE & NON-DRIVE-THROUGH INNER OBSTACLE
    // =========================================================================

    [Test]
    public void WorkingDay_FenceBesideHeadland_TightClearanceTriggersFenceSafeSTurn_AndProtectsInnerObstacle()
    {
        // Part A: Tight west fence alongside Pass 0 rescues with Fence-Safe S-turn inside hard fence
        using (var rig = new WorkingDayRig(ImplementLinkageType.Trailing, uTurnRadius: 10.0, toolWidth: 6.0))
        {
            var fence = new List<Vec2> { new(0.0, 0.0), new(120.0, 0.0), new(120.0, 200.0), new(0.0, 200.0) };
            var boundary = new Boundary
            {
                OuterBoundary = new BoundaryPolygon
                {
                    Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                    IsHard = true
                }
            };
            var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, 1.0)!
                .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();

            // Pass 0 centered at x = 5.0 (left wing at x = 2.0, clearing 1.0 m margin inside x = 0 fence)
            var track = TrackModel.FromABLine("WestFenceAB", new Vec3(2.0, 0.0, 0.0), new Vec3(2.0, 200.0, 0.0));
            var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
            var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = 70.0, NextTrackTurnOffset = 6.0 };

            var built = rig.YouTurnCreation.CreateTurnPath(
                new Position { Easting = 5.0, Northing = 120.0, Heading = 0.0 },
                track,
                headingRadians: 0.0,
                abHeading: 0.0,
                boundary,
                turnLine,
                guidance,
                turn,
                uTurnSkipRows: 0,
                headlandCalculatedWidth: 20.0,
                headlandDistance: 70.0);

            Assert.That(built.Path, Is.Not.Null.And.Count.GreaterThan(5),
                $"Expected fence-safe S-turn beside west fence (blocked={built.ClearanceBlocked})");
            Assert.That(built.UsedFallback, Is.False);

            var clearance = ImplementTurnClearance.Evaluate(
                built.Path!,
                RigGeometry.Geometry(rig.Store.Vehicle, rig.Store.Tool, rig.Store.ActualToolWidth),
                rig.Store.Vehicle.TrackWidth,
                rig.Store.Vehicle.Wheelbase,
                passiveSteerEnabled: true,
                fence,
                null,
                1.0);
            Assert.That(clearance.IsClear, Is.True, $"Built turn intruded hard fence by {clearance.MaxIntrusionM:F2} m");

            // Execute the rescued turn path through GpsPipelineService and verify <= 20 cm WP peak
            rig.Pipeline.SetBoundary(boundary);
            rig.Pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.0);
            rig.Engage();
            rig.Pipeline.YouTurnWorking.IsTriggered = true;
            rig.Pipeline.YouTurnWorking.IsExecuting = true;
            rig.Pipeline.YouTurnWorking.TurnPath = built.Path;
            rig.Pipeline.YouTurnWorking.NextTrack = track;

            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(built.Path![0].Easting, built.Path[0].Northing, built.Path[0].Heading);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            double cmdSteer = 0.0;
            double peakWpErr = 0.0;
            long baseEpochMs = 1_700_300_000_000L;

            for (int i = 0; i < 600; i++)
            {
                double simSec = (i + 1) * 0.05;
                rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                for (int s = 0; s < 5; s++)
                {
                    chain.Step(0.01, cmdSteer, Speed5MphMs, GroundSlope.Flat, GroundSlope.Flat);
                }
                var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                int todMs = (10 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

                var res = rig.LastResult;
                Assert.That(res.IsAutoSteerEngaged, Is.True, $"Unexpected disengage during S-turn at i={i}: {res.DisengageReason}");
                if (res.YouTurn?.JustCompleted == true || res.YouTurn?.IsTriggered != true)
                {
                    break;
                }
                peakWpErr = Math.Max(peakWpErr, Math.Abs(rig.PassiveSteer.LastMpcResult.CurrentWorkingPointErrorM));
                cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
            }

            Assert.That(peakWpErr, Is.LessThanOrEqualTo(0.200), $"Fence-safe S-turn peak {peakWpErr * 100:F2} cm > 20 cm");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero);
        }

        // Part B: Hard non-drive-through inner obstacle triggers GeoStop disengage with logged reason and PGN bit 0 = 0
        using (var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 20, implHz: 20))
        {
            var outer = new List<Vec2> { new(-50, -20), new(120, -20), new(120, 220), new(-50, 220) };
            var obstacle = new List<Vec2> { new(-6, 55), new(14, 55), new(14, 75), new(-6, 75) };
            rig.Pipeline.SetBoundary(new Boundary
            {
                OuterBoundary = new BoundaryPolygon
                {
                    Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                    IsHard = true
                },
                InnerBoundaries =
                [
                    new BoundaryPolygon
                    {
                        Points = obstacle.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                        IsDriveThrough = false
                    }
                ]
            });

            var track = TrackModel.FromABLine("ObsAB", new Vec3(4.0, 0.0, 0.0), new Vec3(4.0, 200.0, 0.0));
            track.NoPassOffset = true;
            rig.Pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.0);
            rig.Engage();

            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(4.0, 40.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            double cmdSteer = 0.0;
            long baseEpochMs = 1_700_310_000_000L;
            bool sawOutOfBounds = false;
            bool sawGeoStopPgn = false;

            for (int i = 0; i < 200; i++)
            {
                double simSec = (i + 1) * 0.05;
                rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                for (int s = 0; s < 5; s++)
                {
                    chain.Step(0.01, cmdSteer, Speed8MphMs, GroundSlope.Flat, GroundSlope.Flat);
                }
                var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                int todMs = (10 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

                var res = rig.LastResult;
                if (res.IsOutOfBounds)
                {
                    sawOutOfBounds = true;
                    sawGeoStopPgn = rig.Udp.LastMachinePgn is { Length: >= 10 } mpgn && mpgn[9] == 1;
                    break;
                }
                cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
            }

            Assert.Multiple(() =>
            {
                Assert.That(sawOutOfBounds, Is.True, "Non-drive-through inner obstacle must trigger IsOutOfBounds");
                Assert.That(sawGeoStopPgn, Is.True, "PGN 239 byte 9 GeoStop must be 1 on obstacle entry");
                Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero);
            });
        }
    }

    // =========================================================================
    // 4. CONTOUR MULTI-PASS CURVED TERRACE (8° HILL) WITH HEADLAND TURNAROUNDS
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void WorkingDay_ContourMultiPass_CurvedTerrace8DegSideHill_WithHeadlandTurnarounds(
        ImplementLinkageType linkage)
    {
        var hill = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        var mpc = RunMultiPassCurvedContour(linkage, hill, passiveSteerEnabled: true);
        var trOnly = RunMultiPassCurvedContour(linkage, hill, passiveSteerEnabled: false);

        TestContext.Out.WriteLine(
            $"[{linkage}] Multi-pass curved contour Pass1 P95={mpc.Pass1P95 * 100:F2} cm " +
            $"(vs tractor-only {trOnly.Pass1P95 * 100:F2} cm), Pass2 P95={mpc.Pass2P95 * 100:F2} cm, " +
            $"contourSolves={mpc.ContourSolves}");

        Assert.Multiple(() =>
        {
            Assert.That(mpc.Disengaged, Is.False, $"Disengaged: {mpc.DisengageReason}");
            Assert.That(mpc.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(mpc.ContourSolves, Is.GreaterThan(50));
            Assert.That(mpc.Pass1P95, Is.LessThanOrEqualTo(0.100), $"Pass 1 P95 {mpc.Pass1P95 * 100:F2} cm > 10 cm");
            Assert.That(mpc.Pass2P95, Is.LessThanOrEqualTo(0.100), $"Pass 2 P95 {mpc.Pass2P95 * 100:F2} cm > 10 cm");
            Assert.That(mpc.Pass1P95, Is.LessThan(trOnly.Pass1P95));
        });
    }

    private static (double Pass1P95, double Pass2P95, long ContourSolves, bool Disengaged, string? DisengageReason, int SpyTrackGuidanceCalls)
        RunMultiPassCurvedContour(ImplementLinkageType linkage, ITerrainSurface terrain, bool passiveSteerEnabled)
    {
        var (refCurve, refPreview) = BuildTerraceCurveTrack(leadInM: 65.0, radiusM: 56.0, arcAngleDeg: 45.0, leadOutM: 95.0);
        var currentStrips = new List<List<Vec3>> { refCurve.Points.Select(p => new Vec3(p.Easting, p.Northing, p.Heading)).ToList() };
        bool disengaged = false;
        string? disengageReason = null;
        long totalContourSolves = 0;
        int totalSpyCalls = 0;

        // Drive each pass in a fresh rig reloading the prior recorded strips (matches Phase9d Gate3 multi-pass chaining)
        List<double> DrivePass(double lateralOffsetM, bool forward, double durationSec, double settleSec)
        {
            using var rig = new WorkingDayRig(linkage, passiveSteerEnabled: passiveSteerEnabled, tractorHz: 20, implHz: 20, toolWidth: 8.0);
            rig.PassiveSteer.SetTerrainSurface(terrain);
            rig.SyncSectionUpdates = true;
            rig.Pipeline.LoadContours(currentStrips);
            rig.Pipeline.SetContourMode(true);

            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            long baseEpochMs = 1_700_400_000_000L;
            double simSec = 0.0;

            var errs = new List<double>();
            double startStation = forward ? 35.0 : refPreview.TotalLengthM - 15.0;
            var startPose = refPreview.SampleAtTravelStation(startStation);
            double heading = forward ? startPose.HeadingRad : ImplementJointGeometry.NormalizeAngle(startPose.HeadingRad + Math.PI);
            double rightE = Math.Cos(startPose.HeadingRad);
            double rightN = -Math.Sin(startPose.HeadingRad);
            chain.Reset(startPose.Easting + rightE * lateralOffsetM, startPose.Northing + rightN * lateralOffsetM, heading);

            // Warm up estimator while disengaged on the headland approach
            rig.SetPainting(false);
            rig.Disengage();
            for (int w = 0; w < 10; w++)
            {
                simSec += 0.05;
                rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                for (int s = 0; s < 5; s++)
                {
                    var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                    var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                    chain.Step(0.01, 0.0, Speed5MphMs, ts, isl);
                }
                var (tf, imf) = sim.GenerateFixes(chain, terrain);
                int todMs = (11 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
            }

            rig.SetPainting(true);
            rig.Engage();
            double cmdSteer = 0.0;
            double passT0 = simSec;
            int ticks = (int)Math.Round(durationSec / 0.05);
            for (int i = 0; i < ticks; i++)
            {
                simSec += 0.05;
                rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                for (int s = 0; s < 5; s++)
                {
                    var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                    var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                    chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
                }

                var (tf, imf) = sim.GenerateFixes(chain, terrain);
                int todMs = (11 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

                var res = rig.LastResult;
                if (!res.IsAutoSteerEngaged || res.AutoSteerDisengagedThisCycle)
                {
                    disengaged = true;
                    disengageReason = res.DisengageReason;
                    break;
                }

                if (simSec - passT0 >= settleSec)
                {
                    double wpE, wpN;
                    if (passiveSteerEnabled && rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } snap)
                    {
                        wpE = snap.WorkingPointE;
                        wpN = snap.WorkingPointN;
                    }
                    else
                    {
                        var wp = ImplementJointGeometry.ComputeWorkingPoint(
                            rig.PassiveSteer.ChainConfig,
                            chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad,
                            chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                        wpE = wp.WorkingE;
                        wpN = wp.WorkingN;
                    }
                    double xte = refPreview.Project(wpE, wpN, hintSegmentIndex: -1).SignedCrossTrackM;
                    errs.Add(Math.Abs(xte - lateralOffsetM));
                }

                cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
            }

            // Finish strip cleanly and carry forward all recorded strips to the next pass
            rig.SetPainting(false);
            for (int f = 0; f < 10; f++)
            {
                simSec += 0.05;
                rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                for (int s = 0; s < 5; s++)
                {
                    var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                    var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                    chain.Step(0.01, cmdSteer, Speed5MphMs, ts, isl);
                }
                var (tf, imf) = sim.GenerateFixes(chain, terrain);
                int todMs = (11 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
            }
            var saved = rig.Pipeline.TakeContoursToSave();
            if (saved.Count > 0)
            {
                currentStrips.AddRange(saved);
            }

            totalContourSolves += rig.PassiveSteer.GetDiagnosticsSnapshot().SolverTiming.ContourSolves;
            totalSpyCalls += rig.SpyTrackGuidance.CallCount;
            return errs;
        }

        var pass1Errs = DrivePass(lateralOffsetM: 8.0, forward: false, durationSec: 46.0, settleSec: 8.0);
        var pass2Errs = disengaged ? new List<double>() : DrivePass(lateralOffsetM: 16.0, forward: true, durationSec: 34.0, settleSec: 8.0);

        return (
            Percentile(pass1Errs, 0.95),
            Percentile(pass2Errs, 0.95),
            totalContourSolves,
            disengaged,
            disengageReason,
            totalSpyCalls);
    }

    // =========================================================================
    // 5. SEAMLESS MODE TRANSITIONS: AB -> CONTOUR -> RECORDED PATH -> AB
    // =========================================================================

    [Test]
    public void WorkingDay_SeamlessModeTransitions_ABLine_Contour_RecordedPath_ABLine_ZeroFalseTrips()
    {
        using var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 20, implHz: 20, toolWidth: 8.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 6.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var abTrack = BuildNorthAbTrack(lengthM: 600.0);
        // Seed contour strip at E = -8.0 so Contour guides cleanly at E = 0.0 (same corridor as AB Pass 0)
        var contourSeed = Enumerable.Range(0, 200).Select(i => new Vec3(-8.0, i * 2.0, 0.0)).ToList();
        var recordedRoute = Enumerable.Range(0, 250).Select(i => new Vec3(1.5, i * 2.0, 0.0)).ToList();
        rig.Pipeline.LoadContours([contourSeed]);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        double simSec = 0.0;
        double cmdSteer = 0.0;
        long baseEpochMs = 1_700_500_000_000L;

        List<double> RunSegment(double durationSec, double settleSec, double targetE)
        {
            var errs = new List<double>();
            double t0 = simSec;
            int ticks = (int)Math.Round(durationSec / 0.05);
            for (int i = 0; i < ticks; i++)
            {
                simSec += 0.05;
                rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                for (int s = 0; s < 5; s++)
                {
                    var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                    var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                    chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
                }

                var (tf, imf) = sim.GenerateFixes(chain, terrain);
                int todMs = (12 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

                var res = rig.LastResult;
                Assert.That(res.IsAutoSteerEngaged, Is.True,
                    $"Disengaged at t={simSec:F2}s (targetE={targetE:F2}, trE={chain.State.TractorE:F2}, wpE={rig.PassiveSteer.CurrentEstimatorSnapshot.WorkingPointE:F2}, wpErr={rig.PassiveSteer.LastMpcResult.CurrentWorkingPointErrorM:F3}, acq={rig.PassiveSteer.LastMpcResult.AcquisitionPhase}, refOff={rig.PassiveSteer.LastMpcResult.LeadInReferenceOffsetM:F3}): {res.DisengageReason}");
                if (simSec - t0 >= settleSec && rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } snap)
                {
                    errs.Add(Math.Abs(snap.WorkingPointE - targetE));
                }
                cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
            }
            return errs;
        }

        // Segment 1: AB line at E = 0.0
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);
        rig.Engage();
        var ab1Errs = RunSegment(durationSec: 16.0, settleSec: 6.0, targetE: 0.0);

        // Segment 2: Live engaged switch -> Contour at E = 0.0
        rig.Pipeline.SetContourMode(true);
        var contourErrs = RunSegment(durationSec: 16.0, settleSec: 8.0, targetE: 0.0);

        // Segment 3: Disengage for one cycle + re-engage -> RecordedPath at E = 1.5
        rig.Disengage();
        rig.Pipeline.SetContourMode(false);
        rig.Pipeline.SetRecordedPathGuidance(null, recordedRoute, 0);
        {
            simSec += 0.05;
            rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
            rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
            for (int s = 0; s < 5; s++)
            {
                var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
            }
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            int todMs = (12 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
            rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
            rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
        }
        rig.Engage();
        var recErrs = RunSegment(durationSec: 18.0, settleSec: 9.0, targetE: 1.5);

        // Segment 4: Live engaged switch -> AB line Pass 0 at E = 0.0
        rig.Pipeline.SetRecordedPathGuidance(null, null, 0);
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);
        var ab2Errs = RunSegment(durationSec: 18.0, settleSec: 9.0, targetE: 0.0);

        var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
        string report = PassiveImplementSteerReport.Build(rig.PassiveSteer);

        Assert.Multiple(() =>
        {
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero);
            Assert.That(diag.SolverTiming.LineSolves, Is.GreaterThan(0));
            Assert.That(diag.SolverTiming.ContourSolves, Is.GreaterThan(0));
            Assert.That(diag.SolverTiming.RecordedPathSolves, Is.GreaterThan(0));
            Assert.That(Percentile(ab1Errs, 0.95), Is.LessThanOrEqualTo(0.050));
            Assert.That(Percentile(contourErrs, 0.95), Is.LessThanOrEqualTo(0.050));
            Assert.That(Percentile(recErrs, 0.95), Is.LessThanOrEqualTo(0.050));
            Assert.That(Percentile(ab2Errs, 0.95), Is.LessThanOrEqualTo(0.050));
            Assert.That(report, Does.Contain("Passive implement steer:"));
            Assert.That(report, Does.Contain("Solver timing:"));
        });
    }

    // =========================================================================
    // 6. FIELD CLOSE & REOPEN PERSISTENCE (HEALED TERRAIN + PAIRING + CONTOURS)
    // =========================================================================

    [Test]
    public void WorkingDay_FieldCloseAndReopen_PersistsHealedTerrain_LearnedPairing_AndContourStrips()
    {
        string sharedRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase10cPersist_" + Guid.NewGuid().ToString("N"));
        try
        {
            string fieldDir = Path.Combine(sharedRoot, "Fields", "NorthTerrace");
            Directory.CreateDirectory(fieldDir);

            // Seed stale flat elevation.csv covering E in [-20, 30], N in [0, 360] at 2 m spacing (0° slope)
            var flatPoints = new List<TerrainElevationSample>();
            for (double e = -20.0; e <= 30.0; e += 4.0)
            {
                for (double n = 0.0; n <= 360.0; n += 4.0)
                {
                    flatPoints.Add(new TerrainElevationSample(e, n, 100.0, 0.0, 0.0, FixQuality: 4));
                }
            }
            var initialGrid = FieldTerrainGrid.FromPoints(flatPoints, new FieldTerrainGridOptions { CellSizeM = 2.0, ExtraBoundsMarginM = 30.0 });
            initialGrid.SaveToFieldDirectory(fieldDir, 41.2565, -95.4123);

            var trueHill = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
            var looseSlip = SlipParameters.NominalTrailingTool with
            {
                Kg = SlipParameters.NominalTrailingTool.Kg * 1.35,
                SoilBias = 1.5 * DegToRad
            };

            int morningWindows;
            double morningLearnedKg;
            double morningLearnedBias;

            // --- Morning session ---
            using (var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 20, implHz: 20, existingTempRoot: sharedRoot))
            {
                var field = new Field
                {
                    Name = "NorthTerrace",
                    DirectoryPath = fieldDir,
                    Origin = new Position { Latitude = 41.2565, Longitude = -95.4123 }
                };
                GeoJsonFieldService.Save(field, tracks: null);
                rig.FieldService.SetActiveField(field);
                rig.SyncSectionUpdates = true;
                rig.SetPainting(true);
                rig.Pipeline.SetContourMode(true);
                rig.Engage();

                var abTrack = BuildNorthAbTrack(lengthM: 400.0);
                rig.Pipeline.SetContourMode(false);
                rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);

                var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig)
                {
                    ImplementSlipParams = looseSlip
                };
                chain.Reset(0.0, 20.0, 0.0);
                var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
                double cmdSteer = 0.0;
                long baseEpochMs = 1_700_600_000_000L;

                // Drive 2 passes (Pass 0 northbound, then Pass 1 northbound at E=8) to heal cells and learn slip
                for (int i = 0; i < 1200; i++)
                {
                    double simSec = (i + 1) * 0.05;
                    rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                    rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                    for (int s = 0; s < 5; s++)
                    {
                        var ts = trueHill.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                        var isl = trueHill.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                        chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
                    }
                    var (tf, imf) = sim.GenerateFixes(chain, trueHill);
                    int todMs = (13 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                    rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                    rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

                    if (!rig.LastResult.IsAutoSteerEngaged)
                    {
                        Assert.Fail($"Morning pass disengaged at i={i}: {rig.LastResult.DisengageReason}");
                    }
                    cmdSteer = rig.LastResult.Guidance?.SteerAngle ?? 0.0;
                    if (chain.State.TractorN >= 210.0) break;
                }

                // Switch to contour briefly to record at least one contour strip
                rig.Pipeline.SetContourMode(true);
                for (int i = 0; i < 100; i++)
                {
                    double simSec = 65.0 + (i + 1) * 0.05;
                    rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                    rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                    for (int s = 0; s < 5; s++)
                    {
                        var ts = trueHill.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                        var isl = trueHill.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                        chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
                    }
                    var (tf, imf) = sim.GenerateFixes(chain, trueHill);
                    int todMs = (13 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                    rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                    rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
                    cmdSteer = rig.LastResult.Guidance?.SteerAngle ?? 0.0;
                }
                rig.SetPainting(false);
                // Advance 12 ticks (~2.1 m forward) with painting off so ContourStep commits the recorded strip
                for (int i = 0; i < 12; i++)
                {
                    double simSec = 70.0 + (i + 1) * 0.05;
                    rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                    rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                    for (int s = 0; s < 5; s++)
                    {
                        var ts = trueHill.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                        var isl = trueHill.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                        chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
                    }
                    var (tf, imf) = sim.GenerateFixes(chain, trueHill);
                    int todMs = (13 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                    rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                    rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
                    cmdSteer = rig.LastResult.Guidance?.SteerAngle ?? 0.0;
                }

                var strips = rig.Pipeline.TakeContoursToSave();
                if (strips.Count > 0)
                {
                    GeoJsonFieldService.AppendContours(fieldDir, strips);
                }

                var tel = rig.PassiveSteer.GetTelemetrySnapshot();
                morningWindows = tel.LearnedWindows;

                // Close field (triggers FlushPersistence -> saves healed elevation.csv + pairing profile)
                rig.FieldService.SetActiveField(null);

                var savedPairing = rig.ConfigService.PairingProfiles.TryLoad("Tractor8R", "TrailingPlanter", ImplementLinkageType.Trailing);
                Assert.That(savedPairing, Is.Not.Null, "Expected pairing profile persisted on field close");
                Assert.That(savedPairing!.ImplementSlipModel, Is.Not.Null);
                morningLearnedKg = savedPairing.ImplementSlipModel!.Effective.Kg;
                morningLearnedBias = savedPairing.ImplementSlipModel.Effective.SoilBias;
                Assert.That(morningWindows, Is.GreaterThanOrEqualTo(2), "Expected RigSlipLearner to accept >= 2 windows");
                Assert.That(strips.Count, Is.GreaterThan(0), "Expected recorded contour strip to persist");
            }

            // Verify healed elevation.csv slope along driven corridor (N = 100..150, E = 0)
            var reloadedGrid = FieldTerrainGrid.LoadFromFieldDirectory(fieldDir, new FieldTerrainGridOptions { ExtraBoundsMarginM = 30.0 });
            double maxHealedAbsDeg = 0.0;
            for (double n = 80.0; n <= 160.0; n += 10.0)
            {
                if (reloadedGrid.TryGetSlopeAt(0.0, n, 0.0, out var slope))
                {
                    maxHealedAbsDeg = Math.Max(maxHealedAbsDeg, Math.Abs(slope.CrossSlopeRad * RadToDeg));
                }
            }
            Assert.That(Math.Abs(maxHealedAbsDeg - 8.0), Is.LessThanOrEqualTo(1.5),
                $"Expected healed cross-slope near 8.0° (±1.5°), got {maxHealedAbsDeg:F2}°");

            // --- Afternoon session (completely fresh services) ---
            using (var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 20, implHz: 20, existingTempRoot: sharedRoot))
            {
                var reopenedField = new Field
                {
                    Name = "NorthTerrace",
                    DirectoryPath = fieldDir,
                    Origin = new Position { Latitude = 41.2565, Longitude = -95.4123 }
                };
                rig.FieldService.SetActiveField(reopenedField);

                var reloadedStrips = GeoJsonFieldService.LoadContours(fieldDir);
                Assert.That(reloadedStrips.Count, Is.GreaterThan(0), "Expected contour strips reloaded from contours.geojson");

                var loadedProfile = rig.ConfigService.PairingProfiles.TryLoad("Tractor8R", "TrailingPlanter", ImplementLinkageType.Trailing);
                var telAfterOpen = rig.PassiveSteer.GetTelemetrySnapshot();
                Assert.Multiple(() =>
                {
                    Assert.That(loadedProfile, Is.Not.Null);
                    Assert.That(telAfterOpen.LearnedWindows, Is.EqualTo(morningWindows));
                    Assert.That(loadedProfile!.ImplementSlipModel!.Effective.Kg, Is.EqualTo(morningLearnedKg).Within(1e-6));
                    Assert.That(loadedProfile.ImplementSlipModel.Effective.SoilBias, Is.EqualTo(morningLearnedBias).Within(1e-6));
                });

                // Drive next contour pass at E = 8.0 using reloaded strips
                rig.Pipeline.LoadContours(reloadedStrips);
                rig.Pipeline.SetContourMode(true);
                rig.Engage();

                var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig)
                {
                    ImplementSlipParams = looseSlip
                };
                chain.Reset(8.0, 40.0, 0.0);
                var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
                double cmdSteer = 0.0;
                long baseEpochMs = 1_700_650_000_000L;
                var errs = new List<double>();

                for (int i = 0; i < 400; i++)
                {
                    double simSec = (i + 1) * 0.05;
                    rig.TestClock.Advance(TimeSpan.FromMilliseconds(50));
                    rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
                    for (int s = 0; s < 5; s++)
                    {
                        var ts = trueHill.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                        var isl = trueHill.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                        chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
                    }
                    var (tf, imf) = sim.GenerateFixes(chain, trueHill);
                    int todMs = (14 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
                    rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
                    rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

                    var res = rig.LastResult;
                    Assert.That(res.IsAutoSteerEngaged, Is.True, $"Afternoon contour disengaged at i={i}: {res.DisengageReason}");
                    if (simSec >= 8.0)
                    {
                        errs.Add(Math.Abs(rig.PassiveSteer.LastMpcResult.CurrentWorkingPointErrorM));
                    }
                    cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
                }

                Assert.Multiple(() =>
                {
                    Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero);
                    Assert.That(Percentile(errs, 0.95), Is.LessThanOrEqualTo(0.050),
                        $"Afternoon contour P95 {Percentile(errs, 0.95) * 100:F2} cm > 5 cm");
                });
            }
        }
        finally
        {
            TryDeleteDirectory(sharedRoot);
        }
    }

    // =========================================================================
    // 7. MID-DAY TOOL & TRACTOR SWAP WITHOUT PAIRING CROSS-CONTAMINATION
    // =========================================================================

    [Test]
    public void WorkingDay_MidDayToolAndTractorSwap_FlushesOldPairingWithoutCrossContamination()
    {
        using var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 20, implHz: 20);
        // Save real profiles on disk: TrailingPlanter & AirSeederTBT on Tractor8R
        rig.ConfigService.SaveProfiles("Tractor8R", "TrailingPlanter");

        ConfigureRig(rig.Store, ImplementLinkageType.TowBetweenTractor, tractorHz: 20, implHz: 20);
        rig.ConfigService.SaveProfiles("Tractor8R", "AirSeederTBT");

        // Switch back to TrailingPlanter and drive until online learning marks pairing dirty
        Assert.That(rig.ConfigService.LoadProfiles("Tractor8R", "TrailingPlanter"), Is.True);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);
        var abTrack = BuildNorthAbTrack(lengthM: 450.0);
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);
        rig.Engage();

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig)
        {
            ImplementSlipParams = SlipParameters.NominalTrailingTool with
            {
                Kg = SlipParameters.NominalTrailingTool.Kg * 1.35,
                SoilBias = 1.5 * DegToRad
            }
        };
        chain.Reset(0.0, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        double cmdSteer = 0.0;
        long baseEpochMs = 1_700_700_000_000L;

        for (int i = 0; i < 800; i++)
        {
            double simSec = (i + 1) * 0.05;
            rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
            for (int s = 0; s < 5; s++)
            {
                var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                chain.Step(0.01, cmdSteer, Speed8MphMs, ts, isl);
            }
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            int todMs = (15 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
            rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
            rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
            cmdSteer = rig.LastResult.Guidance?.SteerAngle ?? 0.0;
            if (rig.PassiveSteer.GetTelemetrySnapshot().LearnedWindows >= 2) break;
        }

        int trailingWindows = rig.PassiveSteer.GetTelemetrySnapshot().LearnedWindows;
        double trailingLearnedKg = rig.ConfigService.PairingProfiles.TryLoad("Tractor8R", "TrailingPlanter", ImplementLinkageType.Trailing)?.ImplementSlipModel?.Effective.Kg ?? double.NaN;
        Assert.That(trailingWindows, Is.GreaterThanOrEqualTo(1), "Expected at least 1 learned window before swap");

        // Mid-day swap WITHOUT calling FlushPersistence() manually
        Assert.That(rig.ConfigService.LoadProfiles("Tractor8R", "AirSeederTBT"), Is.True);

        var tbtTel = rig.PassiveSteer.GetTelemetrySnapshot();
        var persistedTrailing = rig.ConfigService.PairingProfiles.TryLoad("Tractor8R", "TrailingPlanter", ImplementLinkageType.Trailing);
        Assert.Multiple(() =>
        {
            Assert.That(tbtTel.ActivePairingKey, Is.EqualTo("Tractor8R + AirSeederTBT"));
            Assert.That(tbtTel.LearnedWindows, Is.Zero, "Undriven TBT pairing must start fresh with 0 learned windows");
            Assert.That(rig.PassiveSteer.ChainConfig.LinkageType, Is.EqualTo(ImplementLinkageType.TowBetweenTractor));
            Assert.That(persistedTrailing, Is.Not.Null, "Outgoing TrailingPlanter pairing must be flushed on swap");
            Assert.That(persistedTrailing!.LinkageType, Is.EqualTo(ImplementLinkageType.Trailing));
            Assert.That(persistedTrailing.ImplementSlipModel?.TrustedWindowCount ?? 0, Is.EqualTo(trailingWindows));
        });

        double persistedKg = persistedTrailing!.ImplementSlipModel!.Effective.Kg;
        if (!double.IsNaN(trailingLearnedKg))
        {
            Assert.That(persistedKg, Is.GreaterThanOrEqualTo(trailingLearnedKg - 1e-9));
        }

        // Swap back to TrailingPlanter and confirm learned windows & Kg are restored intact
        Assert.That(rig.ConfigService.LoadProfiles("Tractor8R", "TrailingPlanter"), Is.True);
        var restoredTel = rig.PassiveSteer.GetTelemetrySnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(restoredTel.ActivePairingKey, Is.EqualTo("Tractor8R + TrailingPlanter"));
            Assert.That(restoredTel.LearnedWindows, Is.EqualTo(trailingWindows));
            Assert.That(rig.Store.ActiveImplementPairingProfile?.ImplementSlipModel?.Effective.Kg,
                Is.EqualTo(persistedKg).Within(1e-6));
        });
    }

    // =========================================================================
    // 8. U-TURN TICK-0 TO TICK-1 DOUBLE-RESET REGRESSION GUARD
    // =========================================================================

    [Test]
    public void UTurnEntry_Tick0ToTick1_DoesNotDoubleResetMpcOrSpikeSteer()
    {
        using var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 20, implHz: 20, uTurnRadius: 10.0, toolWidth: 8.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var (boundary, headland) = BuildRectangularFieldWithHeadland(-40.0, 180.0, -30.0, 230.0, 24.0);
        rig.Pipeline.SetBoundary(boundary);
        rig.Pipeline.SetHeadlandLine(headland);
        rig.Pipeline.SetHeadlandOn(true);
        rig.Pipeline.SetYouTurnConfig(0, false, 24.0, 24.0);
        rig.Pipeline.SetYouTurnEnabled(true);

        var abTrack = TrackModel.FromABLine("EntryAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 200.0, 0.0));
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);
        rig.Engage();

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(4.0, 90.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        double cmdSteer = 0.0;
        long baseEpochMs = 1_700_800_000_000L;

        // Warm up on Pass 0 for 40 ticks
        for (int i = 0; i < 40; i++)
        {
            double simSec = (i + 1) * 0.05;
            rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
            for (int s = 0; s < 5; s++)
            {
                var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                chain.Step(0.01, cmdSteer, Speed5MphMs, ts, isl);
            }
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            int todMs = (16 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
            rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
            rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);
            cmdSteer = rig.LastResult.Guidance?.SteerAngle ?? 0.0;
        }

        // Trigger manual U-turn right through UTurnStep
        rig.Intents.RequestManualYouTurn(turnLeft: false);

        double? steerTick0 = null;
        double? steerTick1 = null;
        bool completed = false;
        int turnTicks = 0;

        for (int i = 40; i < 1200; i++)
        {
            double simSec = (i + 1) * 0.05;
            rig.Pipeline.NowMs = () => baseEpochMs + (long)Math.Round(simSec * 1000.0);
            for (int s = 0; s < 5; s++)
            {
                var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                chain.Step(0.01, cmdSteer, Speed5MphMs, ts, isl);
            }
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            int todMs = (16 * 3_600_000 + (int)Math.Round(simSec * 1000.0)) % 86_400_000;
            rig.ImplementReceiver.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, imf!.Value, todMs), GpsSource.Gps2);
            rig.AutoSteer.ProcessGpsDatagram(BuildPaogiBytes(rig.Plane, tf, todMs), GpsSource.ModulePort);

            var res = rig.LastResult;
            Assert.That(res.IsAutoSteerEngaged, Is.True, $"Disengaged at i={i}: {res.DisengageReason}");

            if (res.YouTurn?.IsTriggered == true)
            {
                if (turnTicks == 0) steerTick0 = res.Guidance?.SteerAngle;
                else if (turnTicks == 1) steerTick1 = res.Guidance?.SteerAngle;
                turnTicks++;
            }
            if (res.YouTurn?.JustCompleted == true || (turnTicks > 5 && res.YouTurn?.IsTriggered != true))
            {
                completed = true;
                break;
            }
            cmdSteer = res.Guidance?.SteerAngle ?? 0.0;
        }

        Assert.Multiple(() =>
        {
            Assert.That(steerTick0, Is.Not.Null, "Expected turn tick 0 steer");
            Assert.That(steerTick1, Is.Not.Null, "Expected turn tick 1 steer");
            Assert.That(Math.Abs(steerTick1!.Value - steerTick0!.Value), Is.LessThanOrEqualTo(6.0),
                $"Tick 0->1 steer jump ({steerTick0:F2}° -> {steerTick1:F2}°) indicates MPC double-reset");
            Assert.That(completed, Is.True, "Expected manual U-turn to complete cleanly");
            Assert.That(rig.PassiveSteer.GetDiagnosticsSnapshot().SolverTiming.TurnSolves, Is.GreaterThanOrEqualTo(2));
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.Zero);
        });
    }

    // =========================================================================
    // 9. STEADY-STATE 50 HZ ZERO-ALLOCATION HOT PATH (U-TURN + CONTOUR)
    // =========================================================================

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_DuringUTurnAndContour_ZeroHeapAllocations()
    {
        using var rig = new WorkingDayRig(ImplementLinkageType.Trailing, tractorHz: 50, implHz: 50, uTurnRadius: 12.0, toolWidth: 8.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 6.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        // Straight extended turn path so 50 Hz ticks stay smoothly on path inside bounds
        var turnPath = Enumerable.Range(0, 200).Select(i => new Vec3(0.0, i * 0.5, 0.0)).ToList();
        var contourLine = Enumerable.Range(0, 200).Select(i => new Vec3(0.0, i * 0.5, 0.0)).ToList();

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 10.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);

        const int warmupCount = 80;
        const int measureCount = 50;
        int totalCount = warmupCount + measureCount;
        var tFixes = new SimulatedReceiverFix[totalCount];
        var iFixes = new SimulatedReceiverFix[totalCount];
        var posObj = new Position();
        var gpsData = new GpsData
        {
            IsValid = true,
            FixQuality = 4,
            SatellitesInUse = 18,
            Hdop = 0.7,
            DifferentialAge = 0.4,
            ImuValid = true,
            RollValid = true,
            HasDualHeading = true,
            CurrentPosition = posObj
        };

        // Generate continuous trajectory along y=10..
        for (int i = 0; i < totalCount; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, 0.0, Speed5MphMs, ts, isl);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            tFixes[i] = tf;
            iFixes[i] = imf!.Value;
        }

        // (a) Warm up & measure 50 Hz U-turn loop
        for (int i = 0; i < warmupCount; i++)
        {
            var tf = tFixes[i];
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            gpsData.UtcEpochMs = tf.UtcEpochMs;
            gpsData.ImuRoll = tf.RollRad * RadToDeg;
            gpsData.ImuPitch = tf.PitchRad * RadToDeg;
            rig.PassiveSteer.UpdateCycle(
                gpsData, posObj, rig.Plane, tf.Easting, tf.Northing, tf.HeadingRad,
                tf.RollRad * RadToDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: true);
            rig.PassiveSteer.SolveTurnGuidance(turnPath, isReverse: false, out _);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long turnBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = warmupCount; i < totalCount; i++)
        {
            var tf = tFixes[i];
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            gpsData.UtcEpochMs = tf.UtcEpochMs;
            gpsData.ImuRoll = tf.RollRad * RadToDeg;
            gpsData.ImuPitch = tf.PitchRad * RadToDeg;
            rig.PassiveSteer.UpdateCycle(
                gpsData, posObj, rig.Plane, tf.Easting, tf.Northing, tf.HeadingRad,
                tf.RollRad * RadToDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: true);
            rig.PassiveSteer.SolveTurnGuidance(turnPath, isReverse: false, out _);
        }
        long turnAlloc = GC.GetAllocatedBytesForCurrentThread() - turnBefore;

        // (b) Warm up & measure 50 Hz Contour loop on a fresh trajectory starting at y=10
        chain.Reset(0.0, 10.0, 0.0);
        sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);
        for (int i = 0; i < totalCount; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var isl = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, 0.0, Speed5MphMs, ts, isl);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            tFixes[i] = tf with { UtcEpochMs = tFixes[^1].UtcEpochMs + (i + 1) * 20L };
            iFixes[i] = imf!.Value with { UtcEpochMs = iFixes[^1].UtcEpochMs + (i + 1) * 20L };
        }

        for (int i = 0; i < warmupCount; i++)
        {
            var tf = tFixes[i];
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            gpsData.UtcEpochMs = tf.UtcEpochMs;
            gpsData.ImuRoll = tf.RollRad * RadToDeg;
            gpsData.ImuPitch = tf.PitchRad * RadToDeg;
            rig.PassiveSteer.UpdateCycle(
                gpsData, posObj, rig.Plane, tf.Easting, tf.Northing, tf.HeadingRad,
                tf.RollRad * RadToDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: false);
            rig.PassiveSteer.SolveContourGuidance(contourLine, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long contourBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = warmupCount; i < totalCount; i++)
        {
            var tf = tFixes[i];
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            gpsData.UtcEpochMs = tf.UtcEpochMs;
            gpsData.ImuRoll = tf.RollRad * RadToDeg;
            gpsData.ImuPitch = tf.PitchRad * RadToDeg;
            rig.PassiveSteer.UpdateCycle(
                gpsData, posObj, rig.Plane, tf.Easting, tf.Northing, tf.HeadingRad,
                tf.RollRad * RadToDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: false);
            rig.PassiveSteer.SolveContourGuidance(contourLine, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
        }
        long contourAlloc = GC.GetAllocatedBytesForCurrentThread() - contourBefore;

        Assert.Multiple(() =>
        {
            Assert.That(turnAlloc, Is.EqualTo(0), $"Expected 0 B steady-state alloc in 50 Hz U-turn loop, got {turnAlloc} B");
            Assert.That(contourAlloc, Is.EqualTo(0), $"Expected 0 B steady-state alloc in 50 Hz contour loop, got {contourAlloc} B");
        });
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static (Boundary Boundary, List<Vec3> Headland) BuildRectangularFieldWithHeadland(
        double minE, double maxE, double minN, double maxN, double headlandWidthM)
    {
        var fence = new List<Vec2>
        {
            new(minE, minN),
            new(maxE, minN),
            new(maxE, maxN),
            new(minE, maxN)
        };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = true
            }
        };
        var headland = new PolygonOffsetService().CreateInwardOffset(fence, headlandWidthM)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        return (boundary, headland);
    }

    private static TrackModel BuildNorthAbTrack(double lengthM = 500.0) => new()
    {
        Name = "AB North",
        Type = TrackType.ABLine,
        NoPassOffset = true,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3> { new(0.0, 0.0, 0.0), new(0.0, lengthM, 0.0) }
    };

    private static (TrackModel Track, GuidanceLinePreview Preview) BuildTerraceCurveTrack(
        double leadInM, double radiusM, double arcAngleDeg, double leadOutM)
    {
        var pts = new List<Vec3>();
        double step = 1.0;
        for (double s = 0.0; s < leadInM; s += step)
        {
            pts.Add(new Vec3(0.0, s, 0.0));
        }

        double arcAngleRad = arcAngleDeg * DegToRad;
        double arcLen = radiusM * arcAngleRad;
        int arcSteps = Math.Max(12, (int)Math.Ceiling(arcLen / step));
        for (int i = 0; i <= arcSteps; i++)
        {
            double ang = arcAngleRad * i / arcSteps;
            double e = radiusM * (1.0 - Math.Cos(ang));
            double n = leadInM + radiusM * Math.Sin(ang);
            pts.Add(new Vec3(e, n, ang));
        }

        double endE = radiusM * (1.0 - Math.Cos(arcAngleRad));
        double endN = leadInM + radiusM * Math.Sin(arcAngleRad);
        double dirE = Math.Sin(arcAngleRad);
        double dirN = Math.Cos(arcAngleRad);
        for (double s = step; s <= leadOutM; s += step)
        {
            pts.Add(new Vec3(endE + dirE * s, endN + dirN * s, arcAngleRad));
        }

        var track = new TrackModel
        {
            Name = "Terrace R40",
            Type = TrackType.Curve,
            NoPassOffset = true,
            IsActive = true,
            IsVisible = true,
            IsClosed = false,
            Points = pts
        };
        return (track, GuidanceLinePreview.FromTrack(track));
    }

    private static byte[] BuildPaogiBytes(LocalPlane plane, SimulatedReceiverFix fix, int todMs)
    {
        var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(fix.Northing, fix.Easting));
        todMs = ((todMs % 86_400_000) + 86_400_000) % 86_400_000;
        int h = todMs / 3_600_000;
        int m = (todMs % 3_600_000) / 60_000;
        double s = (todMs % 60_000) / 1000.0;
        string timeStr = string.Format(CultureInfo.InvariantCulture, "{0:D2}{1:D2}{2:00.000}", h, m, s);

        double absLat = Math.Abs(wgs.Latitude);
        int latD = (int)Math.Floor(absLat);
        double latM = (absLat - latD) * 60.0;
        string latDir = wgs.Latitude < 0 ? "S" : "N";

        double absLon = Math.Abs(wgs.Longitude);
        int lonD = (int)Math.Floor(absLon);
        double lonM = (absLon - lonD) * 60.0;
        string lonDir = wgs.Longitude < 0 ? "W" : "E";

        double knots = fix.SpeedMs / 0.514444;
        double headingDeg = ImplementJointGeometry.NormalizeAngle(fix.HeadingRad) * RadToDeg;
        double rollDeg = fix.RollRad * RadToDeg;
        double pitchDeg = fix.PitchRad * RadToDeg;

        string body = string.Format(
            CultureInfo.InvariantCulture,
            "PAOGI,{0},{1:D2}{2:00.0000000},{3},{4:D3}{5:00.0000000},{6},{7},18,0.7,{8:F3},0.4,{9:F3},{10:F2},{11:F2},{12:F2},0.0",
            timeStr, latD, latM, latDir, lonD, lonM, lonDir, fix.IsRtkFixed ? 4 : 1,
            fix.AltitudeM, knots, headingDeg, rollDeg, pitchDeg);

        byte xor = 0;
        foreach (char c in body) xor ^= (byte)c;
        return Encoding.ASCII.GetBytes($"${body}*{xor:X2}\r\n");
    }

    private static string EscapePayload(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n");

    private static double ComputeGuessRowP95(
        IReadOnlyList<(double E, double N)> passA,
        IReadOnlyList<(double E, double N)> passB,
        double toolWidthM)
    {
        if (passA.Count == 0 || passB.Count == 0) return double.PositiveInfinity;
        var sortedA = passA.OrderBy(p => p.N).ToList();
        var diffs = new List<double>();
        foreach (var b in passB)
        {
            if (b.N < sortedA[0].N || b.N > sortedA[^1].N) continue;
            int hi = sortedA.BinarySearch(b, Comparer<(double E, double N)>.Create((x, y) => x.N.CompareTo(y.N)));
            double aE;
            if (hi >= 0) aE = sortedA[hi].E;
            else
            {
                hi = ~hi;
                if (hi <= 0 || hi >= sortedA.Count) continue;
                var p0 = sortedA[hi - 1];
                var p1 = sortedA[hi];
                double t = Math.Abs(p1.N - p0.N) > 1e-9 ? (b.N - p0.N) / (p1.N - p0.N) : 0.0;
                aE = p0.E + t * (p1.E - p0.E);
            }
            diffs.Add(Math.Abs(Math.Abs(b.E - aE) - toolWidthM));
        }
        return diffs.Count > 0 ? Percentile(diffs, 0.95) : double.PositiveInfinity;
    }

    private static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = values.OrderBy(v => v).ToArray();
        double idx = Math.Clamp(p, 0.0, 1.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        return sorted[lo] * (1.0 - (idx - lo)) + sorted[hi] * (idx - lo);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }
}
