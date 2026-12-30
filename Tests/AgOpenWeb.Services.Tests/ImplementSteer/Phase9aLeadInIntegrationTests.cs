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
using AgOpenWeb.Models.YouTurn;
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
/// Phase 9a ("Lead-in &amp; pass acquisition") Full-Pipeline Integration Suite.
/// Drives the real <see cref="GpsPipelineService"/>, <see cref="ImplementReceiverService"/>,
/// <see cref="PassiveImplementSteerService"/>, and <see cref="AutoSteerService"/> stack across:
/// - Off-line engagement (+2.5 m lateral + 20° heading) across all 4 linkage types
/// - U-turn execution and landing pass acquisition (direction reversal + stale warm-start reset)
/// - Live nudge / pass snap while engaged
/// - Tight MaxArticulationAngleDeg adaptation
/// - Safety stops during &amp; beyond lead-in (over-envelope engage, corridor runaway, hard articulation)
/// - Zero-allocation 50 Hz steady-state check covering both Acquiring and OnPass cycles
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase9aLeadInIntegrationTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed12MphMs = 5.36448; // 12.0 mph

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

    private sealed class PipelineRig : IDisposable
    {
        public string TempRoot { get; }
        public ConfigurationStore Store { get; }
        public ConfigurationService ConfigService { get; }
        public FieldService FieldService { get; }
        public GpsService GpsService { get; }
        public IUdpCommunicationService Udp { get; }
        public SpyTrackGuidanceService SpyTrackGuidance { get; }
        public AutoSteerService AutoSteerService { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public LocalPlane Plane { get; }
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];

        public PipelineRig(ImplementLinkageType linkage, int rateHz = 20)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase9aTests_" + Guid.NewGuid().ToString("N"));
            string vehiclesDir = Path.Combine(TempRoot, "Vehicles");
            string toolsDir = Path.Combine(TempRoot, "Tools");
            string pairingsDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehiclesDir);
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(pairingsDir);

            Store = new ConfigurationStore();
            ConfigurationStore.SetInstance(Store);
            ConfigureRig(Store, linkage, rateHz);

            var vehicleProfiles = new TestVehicleProfileService(vehiclesDir);
            var toolProfiles = new TestToolProfileService(toolsDir);
            var pairingProfiles = new ImplementPairingProfileService(pairingsDir);
            var settingsSvc = Substitute.For<ISettingsService>();
            settingsSvc.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port,
                GpsUpdateRate = rateHz
            });
            settingsSvc.GetSettingsFilePath().Returns(Path.Combine(TempRoot, "appsettings.json"));

            ConfigService = new ConfigurationService(vehicleProfiles, toolProfiles, settingsSvc, Store, pairingProfiles);
            FieldService = new FieldService();

            GpsService = new GpsService();
            GpsService.Start();

            Udp = Substitute.For<IUdpCommunicationService>();
            Udp.IsConnected.Returns(true);
            Udp.LocalIPAddress.Returns("127.0.0.1");
            Udp.GetLocalIpAddresses().Returns(new[] { "127.0.0.1" });

            SpyTrackGuidance = new SpyTrackGuidanceService();
            var toolPosition = new ToolPositionService(Store);
            var coverage = new CoverageMapService(Store);
            var sectionControl = new SectionControlService(toolPosition, coverage, Store);

            AutoSteerService = new AutoSteerService(SpyTrackGuidance, Udp, GpsService, Store);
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

        private static void ConfigureRig(ConfigurationStore store, ImplementLinkageType linkage, int rateHz)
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
            store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
            store.Connections.MinFixQuality = 4;

            store.Tool.Width = 8.0;
            store.NumSections = 1;
            store.Tool.SetSectionWidth(0, 800.0);
            store.Tool.Overlap = 0.0;
            store.Tool.Offset = 0.0;
            store.Tool.IsPassiveSteerEnabled = true;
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
            try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. Off-Line Engagement Across All 4 Implement Types (Real Pipeline)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void OffLineEngagement_AllLinkages_SideHill_CapturesSmoothlyWithZeroFalseTrips(ImplementLinkageType linkage)
    {
        using var rig = new PipelineRig(linkage, rateHz: 20);
        var abTrack = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(2.50, 5.0, 20.0 * DegToRad);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        var path = GuidanceLinePreview.FromTrack(abTrack);

        rig.EngageOnTrack(abTrack);

        bool sawAcquiring = false;
        bool settledOnPass = false;
        double cmdSteer = 0.0;
        var tailErrors = new List<double>();
        const int totalSteps = 720; // 36 s at 20 Hz

        for (int i = 0; i < totalSteps; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, Speed12MphMs, ts, islp);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            if (iFix.HasValue && linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
            {
                rig.ImplementReceiver.PushSimulatedFix(iFix.Value);
            }
            PushTractorSimulatedFix(rig, tFix);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"[{linkage}] False disengage at step {i}: {rig.LastResult.DisengageReason}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));

            var tel = rig.PassiveSteer.GetTelemetrySnapshot();
            if (tel.AcquisitionPhase == PassAcquisitionPhase.Acquiring) sawAcquiring = true;
            else if (sawAcquiring) settledOnPass = true;

            cmdSteer = rig.LastResult.Guidance.SteerAngle;
            if (i >= totalSteps - 40)
            {
                tailErrors.Add(Math.Abs(path.Project(chain.State.WorkingPointE, chain.State.WorkingPointN).SignedCrossTrackM));
            }
        }

        Assert.That(sawAcquiring, Is.True, $"[{linkage}] Expected telemetry AcquisitionPhase = Acquiring");
        Assert.That(settledOnPass, Is.True, $"[{linkage}] Expected telemetry to transition back to OnPass");
        Assert.That(tailErrors.Max(), Is.LessThanOrEqualTo(0.050),
            $"[{linkage}] Final working-point error {tailErrors.Max() * 100:F2} cm exceeded 5.0 cm");
    }

    // =========================================================================
    // 2. U-Turn Execution -> Landing Pass Acquisition (Direction Reversal)
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void UTurnExecutionToLandingPass_ResetsMpcAndAcquiresSouthboundPassSmoothly(ImplementLinkageType linkage)
    {
        using var rig = new PipelineRig(linkage, rateHz: 20);
        var abTrack = BuildNorthAbTrack(noPassOffset: false);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 6.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        // Pass 0 with noPassOffset=false and 8 m tool width sits at E = 4.0 m
        double pass0CenterE = 4.0;
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(pass0CenterE, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        rig.EngageOnTrack(abTrack, passNumber: 0);

        double cmdSteer = 0.0;
        // Phase A: drive northbound on pass 0 (6 s)
        for (int i = 0; i < 120; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, 4.0, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorSimulatedFix(rig, tf);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Northbound disengage: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        // Phase B: execute a real right-hand U-turn through GpsPipelineService (isInYouTurn = true)
        // Drive the real kinematic chain closed-loop via MPC SolveTurnGuidance along a smooth R = 9.0 m
        // fence-safe S-turn from pass 0 (E = 4.0, North) onto a slightly offset landing line (E = 14.2, South)
        // so tractor, implement, and timestamps stay 100% continuous and Phase C exercises pass acquisition.
        double pass1CenterE = 12.0; // pass 1 = 4.0 + 8.0 m
        double turnStartE = chain.State.TractorE;
        double turnStartN = chain.State.TractorN;
        double landingTargetE = pass1CenterE + 2.2;
        double lateralSpan = Math.Max(4.0, landingTargetE - turnStartE);
        double turnRadiusM = 9.0;

        var turnArcPts = new List<Vec3>();
        for (int s = 1; s <= 10; s++)
        {
            turnArcPts.Add(new Vec3(turnStartE, turnStartN - 10.0 + s, 0.0));
        }
        var sArc = SagittaTurnGeometry.BuildFenceSafeSTurn(
            new Vec3(turnStartE, turnStartN, 0.0),
            theta: 0.0,
            isTurningRight: true,
            turningRadius: turnRadiusM,
            lateral: lateralSpan);
        turnArcPts.AddRange(sArc);
        var arcEnd = sArc[^1];
        for (int s = 1; s <= 12; s++)
        {
            turnArcPts.Add(new Vec3(arcEnd.Easting, arcEnd.Northing - s, Math.PI));
        }

        rig.Pipeline.YouTurnWorking.IsTriggered = true;
        rig.Pipeline.YouTurnWorking.IsExecuting = true;
        rig.Pipeline.YouTurnWorking.TurnPath = turnArcPts;
        rig.Pipeline.YouTurnWorking.NextTrack = abTrack;

        double turnCmdSteer = cmdSteer;
        bool exitedTurn = false;
        for (int a = 0; a < 550; a++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, turnCmdSteer, 3.0, ts, islp);
            var (tfArc, imfArc) = sim.GenerateFixes(chain, terrain);
            rig.ImplementReceiver.PushSimulatedFix(imfArc!.Value);
            PushTractorSimulatedFix(rig, tfArc);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"[{linkage}] Mid-turn disengage at step {a}: {rig.LastResult.DisengageReason}");
            turnCmdSteer = rig.LastResult.Guidance.SteerAngle;

            double errToSouth = ImplementJointGeometry.WrapPi(chain.State.TractorHeadingRad - Math.PI);
            if (a > 120 && Math.Abs(errToSouth) < 10.0 * DegToRad && Math.Abs(chain.State.WorkingPointE - landingTargetE) < 1.0)
            {
                exitedTurn = true;
                break;
            }
        }
        Assert.That(exitedTurn, Is.True, $"[{linkage}] Expected chain to complete right U-turn to southbound heading");

        // Phase C: complete the U-turn onto southbound pass 1 (E = 12.0 m) with residual lateral/heading/articulation offset
        rig.Pipeline.YouTurnWorking.IsTriggered = false;
        rig.Pipeline.YouTurnWorking.IsExecuting = false;
        rig.Pipeline.YouTurnWorking.TurnPath = null;
        rig.Pipeline.YouTurnWorking.NextTrack = null;
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 1, nudgeOffset: 0.0);

        bool sawAcquiring = false;
        bool settledOnPass = false;
        cmdSteer = turnCmdSteer;
        var tailErrors = new List<double>();
        const int landSteps = 1050;

        for (int i = 0; i < landSteps; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, 4.5, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorSimulatedFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"[{linkage}] Landing disengage at step {i}: {rig.LastResult.DisengageReason}, wpE={chain.State.WorkingPointE:F2}, pass1E={pass1CenterE:F2}, hdg={chain.State.TractorHeadingRad * RadToDeg:F1}°, acq={rig.PassiveSteer.GetTelemetrySnapshot().AcquisitionPhase}, refOff={rig.PassiveSteer.GetTelemetrySnapshot().LeadInReferenceOffsetM:F2}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));

            var tel = rig.PassiveSteer.GetTelemetrySnapshot();
            if (tel.AcquisitionPhase == PassAcquisitionPhase.Acquiring) sawAcquiring = true;
            else if (sawAcquiring) settledOnPass = true;

            cmdSteer = rig.LastResult.Guidance.SteerAngle;
            if (i >= landSteps - 40)
            {
                tailErrors.Add(Math.Abs(chain.State.WorkingPointE - pass1CenterE));
            }
        }

        Assert.That(sawAcquiring, Is.True, $"[{linkage}] Expected lead-in acquisition on U-turn landing");
        Assert.That(settledOnPass, Is.True, $"[{linkage}] Expected landing acquisition to complete to OnPass");
        Assert.That(tailErrors.Max(), Is.LessThanOrEqualTo(0.060),
            $"[{linkage}] Post-landing error {tailErrors.Max() * 100:F2} cm exceeded 6.0 cm");
    }

    // =========================================================================
    // 3. Lateral Nudge / Pass Snap While Engaged
    // =========================================================================

    [Test]
    public void LateralNudgeWhileEngaged_EntersAcquiringAndWalksSmoothlyOntoShiftedPass()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20);
        var abTrack = BuildNorthAbTrack(noPassOffset: false);
        rig.PassiveSteer.SetTerrainSurface(FlatTerrainSurface.Instance);

        // With noPassOffset=false and 8 m tool width, pass 0 sits at E = 4.0 m -> nudged +1.8 m = 5.80 m
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(4.0, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        rig.EngageOnTrack(abTrack, passNumber: 0, nudgeOffset: 0.0);

        double cmdSteer = 0.0;
        for (int i = 0; i < 80; i++)
        {
            chain.Step(0.05, cmdSteer, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorSimulatedFix(rig, tf);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        // Apply a 1.8 m lateral nudge (> MaxWorkingPointErrorM = 1.50 m!) while engaged
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 0, nudgeOffset: 1.80);

        bool sawAcquiring = false;
        bool settledOnPass = false;
        for (int i = 0; i < 360; i++)
        {
            chain.Step(0.05, cmdSteer, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorSimulatedFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"False disengage after 1.8 m nudge at step {i}: {rig.LastResult.DisengageReason}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));

            var tel = rig.PassiveSteer.GetTelemetrySnapshot();
            if (tel.AcquisitionPhase == PassAcquisitionPhase.Acquiring) sawAcquiring = true;
            else if (sawAcquiring) settledOnPass = true;

            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        Assert.That(sawAcquiring, Is.True);
        Assert.That(settledOnPass, Is.True);
        Assert.That(Math.Abs(chain.State.WorkingPointE - 5.80), Is.LessThanOrEqualTo(0.050));
    }

    // =========================================================================
    // 4. Tight MaxArticulationAngleDeg Adaptation (42°)
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void TightMaxArticulationLimit42Deg_OffLineCapture_AdaptsLiveWithoutTrippingGuard(ImplementLinkageType linkage)
    {
        using var rig = new PipelineRig(linkage, rateHz: 20);
        rig.Store.Tool.MaxArticulationAngleDeg = 42.0;

        var abTrack = BuildNorthAbTrack();
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(2.20, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        rig.EngageOnTrack(abTrack);

        double cmdSteer = 0.0;
        double maxJointDeg = 0.0;
        for (int i = 0; i < 420; i++)
        {
            chain.Step(0.05, cmdSteer, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorSimulatedFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"[{linkage}] False disengage under 42° limit at step {i}: {rig.LastResult.DisengageReason}");
            var tel = rig.PassiveSteer.GetTelemetrySnapshot();
            maxJointDeg = Math.Max(maxJointDeg, Math.Max(Math.Abs(tel.HitchJointAngleDeg), Math.Abs(tel.SecondHitchJointAngleDeg)));
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        Assert.That(maxJointDeg, Is.LessThanOrEqualTo(42.0));
        Assert.That(Math.Abs(chain.State.WorkingPointE), Is.LessThanOrEqualTo(0.060));
    }

    [Test]
    public void TrailingMaxAngleSetting_FromImplementSettings_ControlsAcquisitionAndJackknifeGuard()
    {
        using (var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20))
        {
            rig.Store.Tool.MaxArticulationAngleDeg = 55.0;
            rig.Store.Tool.TrailingMaxAngle = 42.0;

            var abTrack = BuildNorthAbTrack();
            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(2.20, 5.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig.EngageOnTrack(abTrack);

            double cmdSteer = 0.0;
            double maxJointDeg = 0.0;
            for (int i = 0; i < 420; i++)
            {
                chain.Step(0.05, cmdSteer, 4.5, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                PushTractorSimulatedFix(rig, tf);

                Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                    $"False disengage under TrailingMaxAngle=42° at step {i}: {rig.LastResult.DisengageReason}");
                var tel = rig.PassiveSteer.GetTelemetrySnapshot();
                maxJointDeg = Math.Max(maxJointDeg, Math.Abs(tel.HitchJointAngleDeg));
                cmdSteer = rig.LastResult.Guidance.SteerAngle;
            }

            Assert.That(maxJointDeg, Is.LessThanOrEqualTo(42.0));
            Assert.That(Math.Abs(chain.State.WorkingPointE), Is.LessThanOrEqualTo(0.060));
        }

        using (var guardRig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 10))
        {
            guardRig.Store.Tool.MaxArticulationAngleDeg = 55.0;
            guardRig.Store.Tool.TrailingMaxAngle = 40.0;
            var abTrack = BuildNorthAbTrack();
            guardRig.EngageOnTrack(abTrack);

            var cfg = guardRig.PassiveSteer.ChainConfig;
            double tractorE = 2.0, tractorN = 10.0, tractorH = 0.0;
            double hitchE = tractorE, hitchN = tractorN - cfg.TractorHitchLength;
            double implH = -52.0 * DegToRad;
            double implE = hitchE - Math.Sin(implH) * cfg.ImplementHitchLength;
            double implN = hitchN - Math.Cos(implH) * cfg.ImplementHitchLength;

            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, tractorE, tractorN, tractorH, 0.0);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, implE, implN, implH, 0.0);

            guardRig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(1000, iAntE, iAntN, 102.0, 100.0, implH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor));
            PushTractorSimulatedFix(guardRig, new SimulatedReceiverFix(1000, tAntE, tAntN, 103.1, 100.0, tractorH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor));

            Assert.That(guardRig.LastResult.IsAutoSteerEngaged, Is.False);
            Assert.That(guardRig.LastResult.AutoSteerDisengagedThisCycle, Is.True);
            Assert.That(guardRig.LastResult.DisengageReason, Is.EqualTo(PassiveImplementSteerService.ExcessiveArticulationReason));
        }
    }

    // =========================================================================
    // 5. Safety Guards During & Beyond Lead-In (Zero Fallback)
    // =========================================================================

    [Test]
    public void SafetyStop_EngageBeyondMaxCaptureEnvelope_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        var abTrack = BuildNorthAbTrack();
        rig.EngageOnTrack(abTrack);

        // 7.5 m off an 8 m pass exceeds maxCaptureOffsetM (6.0 m)
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(7.50, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
        PushTractorSimulatedFix(rig, tf);

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(rig.LastResult.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(rig.LastResult.DisengageReason, Is.EqualTo(PassiveImplementSteerService.RunawayWorkingPointErrorReason));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    [Test]
    public void SafetyStop_CorridorRunawayDuringAcquiring_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        rig.Store.Tool.MaxWorkingPointErrorM = 1.20;
        var abTrack = BuildNorthAbTrack();
        rig.EngageOnTrack(abTrack);

        // Start cleanly within capture envelope (+2.5 m)
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(2.50, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf0, imf0) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf0!.Value);
        PushTractorSimulatedFix(rig, tf0);
        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
        Assert.That(rig.PassiveSteer.GetTelemetrySnapshot().AcquisitionPhase, Is.EqualTo(PassAcquisitionPhase.Acquiring));

        // Sudden lateral disturbance pushes implement 2.2 m away from active lead-in corridor (> 1.20 m)
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf1, imf1) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf1!.Value with { Easting = imf1.Value.Easting + 2.20 });
        PushTractorSimulatedFix(rig, tf1 with { Easting = tf1.Easting + 2.20 });

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(rig.LastResult.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(rig.LastResult.DisengageReason, Is.EqualTo(PassiveImplementSteerService.RunawayWorkingPointErrorReason));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    [Test]
    public void SafetyStop_HardArticulationExceededDuringAcquiring_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        rig.Store.Tool.MaxArticulationAngleDeg = 45.0;
        var abTrack = BuildNorthAbTrack();
        rig.EngageOnTrack(abTrack);

        var cfg = rig.PassiveSteer.ChainConfig;
        double tractorE = 2.0, tractorN = 10.0, tractorH = 0.0;
        double hitchE = tractorE, hitchN = tractorN - cfg.TractorHitchLength;
        double implH = -60.0 * DegToRad;
        double implE = hitchE - Math.Sin(implH) * cfg.ImplementHitchLength;
        double implN = hitchN - Math.Cos(implH) * cfg.ImplementHitchLength;

        var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, tractorE, tractorN, tractorH, 0.0);
        var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, implE, implN, implH, 0.0);

        rig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(1000, iAntE, iAntN, 102.0, 100.0, implH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor));
        PushTractorSimulatedFix(rig, new SimulatedReceiverFix(1000, tAntE, tAntN, 103.1, 100.0, tractorH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor));

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(rig.LastResult.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(rig.LastResult.DisengageReason, Is.EqualTo(PassiveImplementSteerService.ExcessiveArticulationReason));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    // =========================================================================
    // 6. Zero Heap Allocation Gate (50 Hz Supervisor Acquisition)
    // =========================================================================

    [Test]
    public void SteadyState50Hz_DuringActiveLeadInAcquisition_AllocatesZeroHeapBytes()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 50);
        var abTrack = BuildNorthAbTrack();
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(2.50, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);

        const int totalFixes = 200;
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
        for (int i = 0; i < 120; i++)
        {
            reusableGps.UtcEpochMs = tFixes[i].UtcEpochMs;
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            rig.PassiveSteer.UpdateCycle(reusableGps, positions[i], rig.Plane, tFixes[i].Easting, tFixes[i].Northing, tFixes[i].HeadingRad, 0.0, 0.0, 0.0, false, true);
            rig.PassiveSteer.SolveLineGuidance(abTrack, 0, 0.0, true, false, false);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 120; i < 170; i++)
        {
            reusableGps.UtcEpochMs = tFixes[i].UtcEpochMs;
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            rig.PassiveSteer.UpdateCycle(reusableGps, positions[i], rig.Plane, tFixes[i].Easting, tFixes[i].Northing, tFixes[i].HeadingRad, 0.0, 0.0, 0.0, false, true);
            rig.PassiveSteer.SolveLineGuidance(abTrack, 0, 0.0, true, false, false);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(allocAfter - allocBefore, Is.EqualTo(0),
            $"Expected 0 B heap allocation across 50 Hz UpdateCycle + SolveLineGuidance during active acquisition, got {allocAfter - allocBefore} B");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static TrackModel BuildNorthAbTrack(bool noPassOffset = true) => new()
    {
        Name = "AB North",
        Type = TrackType.ABLine,
        NoPassOffset = noPassOffset,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3>
        {
            new(0.0, -50.0, 0.0),
            new(0.0, 500.0, 0.0)
        }
    };

    private static void PushTractorSimulatedFix(PipelineRig rig, SimulatedReceiverFix fix)
    {
        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(fix.Northing, fix.Easting));
        var data = new GpsData
        {
            UtcEpochMs = fix.UtcEpochMs,
            SentenceType = GpsSentenceType.Paogi,
            FixQuality = fix.IsRtkFixed ? 4 : 1,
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

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir) : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir) : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
