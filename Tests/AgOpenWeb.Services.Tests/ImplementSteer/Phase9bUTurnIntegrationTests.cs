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
using AgOpenWeb.Models.Tool;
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
/// Phase 9b ("Implement-aware U-turns &amp; S-turns beside fence") full-pipeline integration suite.
/// Exercises real <see cref="GpsPipelineService"/> + <see cref="UTurnStep"/> +
/// <see cref="YouTurnCreationService"/> + <see cref="PassiveImplementSteerService"/> +
/// simulated tractor/implement kinematics across all 4 linkage types.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase9bUTurnIntegrationTests
{
    private const double DegToRad = Math.PI / 180.0;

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
        public SpyTrackGuidanceService SpyTrackGuidance { get; }
        public AutoSteerService AutoSteerService { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public YouTurnCreationService YouTurnCreation { get; }
        public GpsPipelineService Pipeline { get; }
        public LocalPlane Plane { get; }
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];

        public PipelineRig(ImplementLinkageType linkage, int rateHz = 20, double uTurnRadius = 12.0, double toolWidth = 8.0)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase9bTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(TempRoot, "Vehicles"));
            Directory.CreateDirectory(Path.Combine(TempRoot, "Tools"));
            Directory.CreateDirectory(Path.Combine(TempRoot, "ImplementSteerPairings"));

            Store = new ConfigurationStore();
            ConfigurationStore.SetInstance(Store);
            ConfigureRig(Store, linkage, rateHz, uTurnRadius, toolWidth);

            var vehicleProfiles = new TestVehicleProfileService(Path.Combine(TempRoot, "Vehicles"));
            var toolProfiles = new TestToolProfileService(Path.Combine(TempRoot, "Tools"));
            var pairingProfiles = new ImplementPairingProfileService(Path.Combine(TempRoot, "ImplementSteerPairings"));
            var settingsSvc = Substitute.For<ISettingsService>();
            settingsSvc.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port,
                ImplementGpsUpdateRate = rateHz,
                GpsUpdateRate = rateHz
            });
            settingsSvc.GetSettingsFilePath().Returns(Path.Combine(TempRoot, "appsettings.json"));

            ConfigService = new ConfigurationService(vehicleProfiles, toolProfiles, settingsSvc, Store, pairingProfiles);
            FieldService = new FieldService();

            GpsService = new GpsService();
            GpsService.Start();

            var udp = Substitute.For<IUdpCommunicationService>();
            udp.IsConnected.Returns(true);
            udp.LocalIPAddress.Returns("127.0.0.1");
            udp.GetLocalIpAddresses().Returns(new[] { "127.0.0.1" });

            SpyTrackGuidance = new SpyTrackGuidanceService();
            var toolPosition = new ToolPositionService(Store);
            var coverage = new CoverageMapService(Store);
            var sectionControl = new SectionControlService(toolPosition, coverage, Store);

            AutoSteerService = new AutoSteerService(SpyTrackGuidance, udp, GpsService, Store);
            AutoSteerService.SetToolPositionService(toolPosition);
            AutoSteerService.Start();

            ImplementReceiver = new ImplementReceiverService(Store, NullLogger<ImplementReceiverService>.Instance);
            PassiveSteer = new PassiveImplementSteerService(
                Store, ConfigService, FieldService, ImplementReceiver, AutoSteerService,
                NullLogger<PassiveImplementSteerService>.Instance);
            PassiveSteer.Start();

            var headingFusion = new GpsHeadingFusionService(Store);
            var audio = Substitute.For<IAudioService>();
            YouTurnCreation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), Store);
            var youTurnStateMachine = new YouTurnStateMachine(
                YouTurnCreation,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Store),
                NullLogger<YouTurnStateMachine>.Instance,
                Store);

            Pipeline = new GpsPipelineService(
                GpsService, toolPosition, SpyTrackGuidance, sectionControl, coverage,
                AutoSteerService, new YouTurnGuidanceService(), youTurnStateMachine, audio,
                new PipelineIntents(), headingFusion, NullLogger<GpsPipelineService>.Instance,
                Store, new PositionEstimator(), turnPlanner: null,
                passiveImplementSteerService: PassiveSteer);

            Plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetSimulatorEnabled(true);
            Pipeline.SynchronousMode = true;
            Pipeline.CycleCompleted += r => Results.Add(r);
            Pipeline.Start();
        }

        private static void ConfigureRig(ConfigurationStore store, ImplementLinkageType linkage, int rateHz, double uTurnRadius, double toolWidth)
        {
            store.ActiveVehicleProfileName = "Tractor8R";
            store.ActiveToolProfileName = linkage.ToString();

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
            store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
            store.Connections.MinFixQuality = 4;

            store.Tool.Width = toolWidth;
            store.NumSections = 1;
            store.Tool.SetSectionWidth(0, toolWidth * 100.0);
            store.Tool.Overlap = 0.0;
            store.Tool.Offset = 0.0;
            store.Tool.IsPassiveSteerEnabled = true;
            store.Tool.HasDedicatedImplementRoll = true;
            store.Tool.ImplementAntennaHeight = 2.00;
            store.Tool.ImplementAntennaBehindAxle = 0.0;
            store.Tool.ImplementAntennaOffset = 0.0;
            store.Tool.MaxWorkingPointErrorM = 1.50;
            store.Tool.MaxArticulationAngleDeg = 55.0;

            store.Guidance.UTurnRadius = uTurnRadius;
            store.Guidance.UTurnDistanceFromBoundary = 1.0;
            store.Guidance.UTurnExtension = 22.0;
            store.Guidance.UTurnStyle = (int)YouTurnType.SagittaStyle;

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

        public void EngageOnTrack(TrackModel track, int passNumber = 0)
        {
            Pipeline.SetActiveTrack(track, passNumber, nudgeOffset: 0.0);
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
    // 1. End-to-End Pipeline U-Turn Across All 4 Linkage Types
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void EndToEndUTurn_AllLinkages_TracksTurnWithin20Cm_AndLandsAligned(ImplementLinkageType linkage)
    {
        using var rig = new PipelineRig(linkage, rateHz: 20, uTurnRadius: 12.0, toolWidth: 8.0);
        double toolW = 8.0;
        var abTrack = TrackModel.FromABLine("NorthAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 260.0, 0.0));
        double pass0E = toolW * 0.5;   // 4.0 m
        double pass1E = toolW * 1.5;   // 12.0 m

        // Build a complete turn path with realistic entry leg + fence-safe S-turn + exit leg
        var turnPath = new List<Vec3>();
        for (int i = 0; i < 40; i++) turnPath.Add(new Vec3(pass0E, 60.0 + i * 0.5, 0.0));
        var arc = SagittaTurnGeometry.BuildFenceSafeSTurn(new Vec3(pass0E, 80.0, 0.0), 0.0, isTurningRight: true, turningRadius: 12.0, lateral: 8.0);
        turnPath.AddRange(arc);
        var arcEnd = arc[^1];
        for (int i = 1; i <= 50; i++) turnPath.Add(new Vec3(arcEnd.Easting, arcEnd.Northing - i * 0.5, Math.PI));

        var preview = GuidanceLinePreview.FromCurve(turnPath, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(pass0E, 52.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        rig.EngageOnTrack(abTrack, passNumber: 0);

        double cmdSteer = 0.0;
        double speedMs = linkage == ImplementLinkageType.TowBetweenTractor ? 2.5 : 3.0;

        // Warm up northbound on pass 0 so UTurnStep settles abTrack (no ForgetTrack wipe on tick 0)
        for (int w = 0; w < 20; w++)
        {
            chain.Step(0.05, cmdSteer, speedMs, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            if (imf.HasValue && linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
                rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"[{linkage}] Warm-up disengage: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        // Engage executing U-turn through the real pipeline
        rig.Pipeline.YouTurnWorking.IsTriggered = true;
        rig.Pipeline.YouTurnWorking.IsExecuting = true;
        rig.Pipeline.YouTurnWorking.TurnPath = turnPath;
        rig.Pipeline.YouTurnWorking.NextTrack = abTrack;
        rig.Pipeline.YouTurnWorking.PlannedNextPath = 1;
        rig.Pipeline.YouTurnWorking.HasCompletedFirstTurn = false;

        double peakTurnWpErr = 0.0;
        int prevSeg = 0;
        int turnSteps = 0;
        bool completedTurn = false;

        for (int step = 0; step < 1200; step++)
        {
            turnSteps++;
            chain.Step(0.05, cmdSteer, speedMs, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            if (imf.HasValue && linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
                rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"[{linkage}] Disengaged during turn at step {step}: {rig.LastResult.DisengageReason}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0), "Must never fall back to tractor-only TrackGuidance");
            Assert.That(rig.PassiveSteer.LastMpcResult.IsValid, Is.True, "Healthy turn must be driven by valid MPC result");

            cmdSteer = rig.LastResult.Guidance.SteerAngle;

            if (!rig.Pipeline.YouTurnWorking.IsTriggered)
            {
                completedTurn = true;
                break;
            }

            var wpProj = preview.ProjectMonotonic(chain.State.WorkingPointE, chain.State.WorkingPointN, prevSeg, 2, 14, chain.State.ImplementHeadingRad);
            prevSeg = Math.Max(prevSeg, wpProj.SegmentIndex);
            peakTurnWpErr = Math.Max(peakTurnWpErr, Math.Abs(wpProj.SignedCrossTrackM));
        }

        Assert.That(completedTurn, Is.True, $"[{linkage}] Expected turn to complete via pipeline");
        Assert.That(turnSteps, Is.GreaterThan(100), $"[{linkage}] Expected full U-turn execution, got only {turnSteps} steps");
        Assert.That(peakTurnWpErr, Is.LessThanOrEqualTo(0.20),
            $"[{linkage}] Peak turn working-point error {peakTurnWpErr * 100:F2} cm exceeded 20.0 cm");

        // Continue onto southbound next pass (pass 1 = 12.0 m) and assert working-point alignment
        rig.Pipeline.SetActiveTrack(abTrack, passNumber: 1, nudgeOffset: 0.0);
        for (int i = 0; i < 200; i++)
        {
            chain.Step(0.05, cmdSteer, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            if (imf.HasValue && linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
                rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"[{linkage}] Post-turn disengage at i={i}: {rig.LastResult.DisengageReason}, wpE={chain.State.WorkingPointE:F2}, pass1E={pass1E:F2}, hdg={chain.State.TractorHeadingRad * 180 / Math.PI:F1}°, acq={rig.PassiveSteer.GetTelemetrySnapshot().AcquisitionPhase}, refOff={rig.PassiveSteer.GetTelemetrySnapshot().LeadInReferenceOffsetM:F2}");
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        double landingWpErr = Math.Abs(chain.State.WorkingPointE - pass1E);
        Assert.That(landingWpErr, Is.LessThanOrEqualTo(0.15),
            $"[{linkage}] Post-turn landing error {landingWpErr * 100:F2} cm exceeded 15.0 cm");
    }

    // =========================================================================
    // 2. S-Turn Beside Hard Side Fence (Planning + Clearance + Closed-Loop)
    // =========================================================================

    [Test]
    public void STurnBesideHardWestFence_ClearsFence_AndTracksWithin20Cm()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20, uTurnRadius: 10.0, toolWidth: 6.0);
        // Hard rectangular field: west fence at x = 0, north fence at y = 200
        var fence = new List<Vec2> { new(0, 0), new(120, 0), new(120, 200), new(0, 200) };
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

        // Pass 0 sits at x = 5.0 (edge at x = 2.0, clearing 1.0 m margin inside west fence at x = 0).
        // Turning RIGHT onto pass 1 (x = 11.0): Sagitta kicks LEFT toward x = 0 -> fence-safe S-turn keeps clear!
        var track = TrackModel.FromABLine("WestFenceAB", new Vec3(2.0, 0.0, 0.0), new Vec3(2.0, 200.0, 0.0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = 70.0, NextTrackTurnOffset = 6.0 };

        var built = rig.YouTurnCreation.CreateTurnPath(
            new Position { Easting = 5.0, Northing = 120.0, Heading = 0.0 },
            track, headingRadians: 0.0, abHeading: 0.0, boundary, turnLine,
            guidance, turn, uTurnSkipRows: 0, headlandCalculatedWidth: 20.0, headlandDistance: 70.0);

        Assert.That(built.Path, Is.Not.Null, $"Expected fence-safe S-turn beside west fence (blocked={built.ClearanceBlocked})");
        Assert.That(built.UsedFallback, Is.False);

        // Verify full passive-steer clearance against the hard west/north fences
        var clearance = ImplementTurnClearance.Evaluate(
            built.Path!, RigGeometry.Geometry(rig.Store.Vehicle, rig.Store.Tool, rig.Store.ActualToolWidth),
            rig.Store.Vehicle.TrackWidth, rig.Store.Vehicle.Wheelbase, passiveSteerEnabled: true,
            fence, null, 1.0);
        Assert.That(clearance.IsClear, Is.True, $"Built turn intruded hard fence by {clearance.MaxIntrusionM:F2} m");
    }

    // =========================================================================
    // 3. Hard Outer Fence Refusal When No Forward Turn Clears
    // =========================================================================

    [Test]
    public void HardOuterFence_PassTooCloseForImplement_ReturnsClearanceBlocked()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20, uTurnRadius: 10.0, toolWidth: 8.0);
        var fence = new List<Vec2> { new(0, 0), new(120, 0), new(120, 200), new(0, 200) };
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

        // Pass 0 centered at x = 3.0 with 8 m width -> left wing at x = -1.0 (outside fence!). Must refuse.
        var track = TrackModel.FromABLine("TooCloseAB", new Vec3(-1.0, 0.0, 0.0), new Vec3(-1.0, 200.0, 0.0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = 70.0, NextTrackTurnOffset = 8.0 };

        var built = rig.YouTurnCreation.CreateTurnPath(
            new Position { Easting = 3.0, Northing = 120.0, Heading = 0.0 },
            track, headingRadians: 0.0, abHeading: 0.0, boundary, turnLine,
            guidance, turn, uTurnSkipRows: 0, headlandCalculatedWidth: 20.0, headlandDistance: 70.0);

        Assert.That(built.Path, Is.Null);
        Assert.That(built.ClearanceBlocked, Is.True);
    }

    // =========================================================================
    // 4. Mid-Turn Safety Stops With Zero Fallback
    // =========================================================================

    [TestCase("impl_dropout")]
    [TestCase("tractor_rtk_loss")]
    [TestCase("reverse")]
    public void MidTurnSafetyFault_DisengagesImmediately_WithZeroFallback(string faultKind)
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20, uTurnRadius: 12.0, toolWidth: 8.0);
        var abTrack = TrackModel.FromABLine("NorthAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 260.0, 0.0));
        var turnPath = new List<Vec3>();
        for (int i = 0; i < 40; i++) turnPath.Add(new Vec3(4.0, 60.0 + i * 0.5, 0.0));
        turnPath.AddRange(SagittaTurnGeometry.BuildFenceSafeSTurn(new Vec3(4.0, 80.0, 0.0), 0.0, true, 12.0, 8.0));

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(4.0, 62.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        rig.EngageOnTrack(abTrack, passNumber: 0);
        rig.Pipeline.YouTurnWorking.IsTriggered = true;
        rig.Pipeline.YouTurnWorking.IsExecuting = true;
        rig.Pipeline.YouTurnWorking.TurnPath = turnPath;
        rig.Pipeline.YouTurnWorking.NextTrack = abTrack;

        double cmdSteer = 0.0;
        for (int i = 0; i < 20; i++)
        {
            chain.Step(0.05, cmdSteer, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Pre-fault disengage at i={i}: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        if (faultKind == "impl_dropout")
        {
            for (int i = 0; i < 8; i++)
            {
                chain.Step(0.05, cmdSteer, 3.0, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                PushTractorFix(rig, tf);
                if (!rig.LastResult.IsAutoSteerEngaged) break;
            }
        }
        else if (faultKind == "tractor_rtk_loss")
        {
            chain.Step(0.05, cmdSteer, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf with { IsRtkFixed = false }, fixQuality: 2);
        }
        else
        {
            for (int i = 0; i < 6; i++)
            {
                chain.Step(0.05, cmdSteer, -1.5, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                // Keep vehicle heading forward while positions step backward so the pipeline detects reverse travel
                PushTractorFix(rig, tf with { SpeedMs = 1.5 });
                if (!rig.LastResult.IsAutoSteerEngaged) break;
            }
        }

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False, $"[{faultKind}] Expected immediate mid-turn disengage");
        Assert.That(rig.LastResult.DisengageReason, Is.Not.Null.And.Not.Empty, $"[{faultKind}] Expected explicit disengage reason");
        Assert.That(rig.LastResult.Guidance.SteerAngle, Is.EqualTo(0.0));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0), "Zero fallback to tractor-only TrackGuidance");
    }

    // =========================================================================
    // 5. Existing Guards & Inner Non-Drive-Through Obstacle Clearance
    // =========================================================================

    [Test]
    public void ExistingGuards_BoundaryGeoStopAndSpeedLimits_StillFireWithPassiveSteerEnabled()
    {
        // Speed limit guard (active when not running in simulator mode, matching AgOpenGPS)
        using (var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20, uTurnRadius: 12.0, toolWidth: 8.0))
        {
            rig.Pipeline.SetSimulatorEnabled(false);
            rig.Store.AutoSteer.MaxSteerSpeed = 10.0; // km/h
            var abTrack = TrackModel.FromABLine("NorthAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 260.0, 0.0));
            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(4.0, 62.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig.EngageOnTrack(abTrack, passNumber: 0);

            for (int i = 0; i < 6; i++)
            {
                chain.Step(0.05, 0.0, 2.0, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                PushTractorFix(rig, tf);
            }
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Expected engaged before speed limit check: {rig.LastResult.DisengageReason}");

            // Exceed max steer speed (10 km/h ≈ 2.78 m/s -> inject 6.0 m/s ≈ 21.6 km/h)
            chain.Step(0.05, 0.0, 6.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tfFast, imfFast) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imfFast!.Value);
            PushTractorFix(rig, tfFast);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False, "Max speed guard must disengage with passive steer enabled");
            Assert.That(rig.LastResult.Guidance.SteerAngle, Is.EqualTo(0.0));
        }

        // GeoStop outer boundary exit guard
        using (var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20, uTurnRadius: 12.0, toolWidth: 8.0))
        {
            var fence = new List<Vec2> { new(0, 0), new(100, 0), new(100, 200), new(0, 200) };
            rig.Pipeline.SetBoundary(new Boundary
            {
                OuterBoundary = new BoundaryPolygon
                {
                    Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                    IsHard = true
                }
            });

            var abTrack = TrackModel.FromABLine("NorthAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 260.0, 0.0));
            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(4.0, 190.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig.EngageOnTrack(abTrack, passNumber: 0);

            for (int i = 0; i < 4; i++)
            {
                chain.Step(0.05, 0.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                PushTractorFix(rig, tf);
            }
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Expected engaged before GeoStop check: {rig.LastResult.DisengageReason}");
            Assert.That(rig.LastResult.IsOutOfBounds, Is.False);

            // Step outside north boundary (y = 202.0 > 200.0): geoStop / IsOutOfBounds must assert true
            chain.Reset(4.0, 202.0, 0.0);
            var (tfOut, imfOut) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imfOut!.Value);
            PushTractorFix(rig, tfOut);
            Assert.That(rig.LastResult.IsOutOfBounds, Is.True, "GeoStop / IsOutOfBounds flag must assert outside outer boundary with passive steer enabled");
        }
    }

    [Test]
    public void InnerNonDriveThroughObstacle_PassiveSteerTurn_RefusedOrCleared()
    {
        using var rig = new PipelineRig(ImplementLinkageType.Trailing, rateHz: 20, uTurnRadius: 10.0, toolWidth: 8.0);
        var outer = new List<Vec2> { new(0, 0), new(120, 0), new(120, 200), new(0, 200) };
        // Non-drive-through inner obstacle directly across the pass-0 / pass-1 headland turn zone
        var obstacle = new List<Vec2> { new(4, 180), new(22, 180), new(22, 196), new(4, 196) };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = false
            },
            InnerBoundaries =
            {
                new BoundaryPolygon
                {
                    Points = obstacle.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                    IsDriveThrough = false
                }
            }
        };
        var turnLine = new PolygonOffsetService().CreateInwardOffset(outer, 1.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();

        var track = TrackModel.FromABLine("ObsAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 200.0, 0.0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = 70.0, NextTrackTurnOffset = 8.0 };

        var built = rig.YouTurnCreation.CreateTurnPath(
            new Position { Easting = 4.0, Northing = 120.0, Heading = 0.0 },
            track, headingRadians: 0.0, abHeading: 0.0, boundary, turnLine,
            guidance, turn, uTurnSkipRows: 0, headlandCalculatedWidth: 20.0, headlandDistance: 70.0);

        if (built.Path != null)
        {
            var clearance = ImplementTurnClearance.Evaluate(
                built.Path,
                RigGeometry.Geometry(rig.Store.Vehicle, rig.Store.Tool, rig.Store.ActualToolWidth),
                rig.Store.Vehicle.TrackWidth,
                rig.Store.Vehicle.Wheelbase,
                passiveSteerEnabled: true,
                hardOuterPolygon: null,
                innerObstaclePolygons: new[] { obstacle },
                marginM: 1.0);
            Assert.That(clearance.IsClear, Is.True, $"Built turn intruded inner obstacle by {clearance.InnerIntrusionM:F2} m");
        }
        else
        {
            Assert.That(built.ClearanceBlocked, Is.True);
        }
    }

    // =========================================================================
    // 6. 50 Hz Zero-Allocation Hot-Path Gate During Turn
    // =========================================================================

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_DuringTurn_AllocatesZeroBytes()
    {
        using var rig = new PipelineRig(ImplementLinkageType.TowBetweenTractor, rateHz: 50, uTurnRadius: 12.0, toolWidth: 8.0);
        var abTrack = TrackModel.FromABLine("NorthAB", new Vec3(0.0, 0.0, 0.0), new Vec3(0.0, 260.0, 0.0));
        var turnPath = new List<Vec3>();
        for (int i = 0; i < 40; i++) turnPath.Add(new Vec3(4.0, 60.0 + i * 0.5, 0.0));
        turnPath.AddRange(SagittaTurnGeometry.BuildFenceSafeSTurn(new Vec3(4.0, 80.0, 0.0), 0.0, true, 12.0, 8.0));

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(4.0, 62.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);
        rig.EngageOnTrack(abTrack, passNumber: 0);
        rig.Pipeline.YouTurnWorking.IsTriggered = true;
        rig.Pipeline.YouTurnWorking.IsExecuting = true;
        rig.Pipeline.YouTurnWorking.TurnPath = turnPath;
        rig.Pipeline.YouTurnWorking.NextTrack = abTrack;

        const int totalFixes = 120;
        var tFixes = new SimulatedReceiverFix[totalFixes];
        var iFixes = new SimulatedReceiverFix[totalFixes];
        var positions = new Position[totalFixes];
        for (int i = 0; i < totalFixes; i++)
        {
            chain.Step(0.02, 0.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            tFixes[i] = tf;
            iFixes[i] = imf!.Value;
            positions[i] = new Position
            {
                Easting = tf.Easting,
                Northing = tf.Northing,
                Altitude = tf.AltitudeM,
                Heading = tf.HeadingRad * (180.0 / Math.PI),
                Speed = tf.SpeedMs
            };
        }

        var reusableGps = new GpsData { IsValid = true, FixQuality = 4, RollValid = true, ImuValid = true };
        for (int i = 0; i < 40; i++)
        {
            reusableGps.UtcEpochMs = tFixes[i].UtcEpochMs;
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            rig.PassiveSteer.UpdateCycle(reusableGps, positions[i], rig.Plane, tFixes[i].Easting, tFixes[i].Northing, tFixes[i].HeadingRad, 0.0, 0.0, 0.0, false, true, isInYouTurn: true);
            rig.PassiveSteer.SolveTurnGuidance(turnPath, false, out _);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 40; i < 90; i++)
        {
            reusableGps.UtcEpochMs = tFixes[i].UtcEpochMs;
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            rig.PassiveSteer.UpdateCycle(reusableGps, positions[i], rig.Plane, tFixes[i].Easting, tFixes[i].Northing, tFixes[i].HeadingRad, 0.0, 0.0, 0.0, false, true, isInYouTurn: true);
            rig.PassiveSteer.SolveTurnGuidance(turnPath, false, out _);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(after - before, Is.EqualTo(0), $"UpdateCycle + SolveTurnGuidance must allocate 0 bytes in steady state, got {after - before} B");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void PushTractorFix(PipelineRig rig, SimulatedReceiverFix fix, int fixQuality = 4)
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
            ImuRoll = fix.RollRad * (180.0 / Math.PI),
            ImuPitch = fix.PitchRad * (180.0 / Math.PI),
            CurrentPosition = new Position
            {
                Latitude = wgs.Latitude,
                Longitude = wgs.Longitude,
                Altitude = fix.AltitudeM,
                Easting = fix.Easting,
                Northing = fix.Northing,
                Heading = ImplementJointGeometry.NormalizeAngle(fix.HeadingRad) * (180.0 / Math.PI),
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
