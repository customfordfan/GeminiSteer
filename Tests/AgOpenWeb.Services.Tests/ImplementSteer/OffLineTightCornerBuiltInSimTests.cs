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
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Implement;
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
/// Closed-loop built-in simulator diagnostics reproducing the off-line articulated engage
/// accelerating into a sharp ~115° right corner (JD 8260R + 40 ft 16-section 1770NT trailing planter).
/// </summary>
[TestFixture]
[NonParallelizable]
public class OffLineTightCornerBuiltInSimTests
{
    private const double OriginLat = 41.2565;
    private const double OriginLon = -95.4123;
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double MetersPerInch = 0.0254;
    private const double Speed4MphMs = 1.78816;
    private const double Speed6MphMs = 2.68224;
    private const double SimDtSec = 1.0 / 30.0;

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir) : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir) : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }

    private sealed record RunMetrics(
        string Label,
        double AcqDist4InM,
        double AcqTime4InSec,
        double AcqDist2InM,
        double AcqTime2InSec,
        double MaxOutwardExcursionIn,
        double SteerAwayDurationSec,
        double MaxOvershootPastZeroIn,
        double MaxTractorOvershootPastZeroIn,
        double MaxArticulationDeg,
        double CornerExitPctWithin2In,
        double CornerExitPctWithin3In,
        double CornerExitRmsWpXteIn,
        double CornerExitP95WpXteIn,
        double CornerExitMaxWpXteIn,
        double CornerExitMaxStationM,
        double ExitTailMeanWpXteIn,
        double ExitTailMaxWpXteIn,
        double MaxCmdDeg,
        double MaxWheelDeg,
        double MinEta,
        double FinalEta,
        double MeanSolveMs,
        double MaxSolveMs,
        int DisengageCount,
        string? LastDisengageReason,
        double TotalDistanceM,
        int StepCount);

    private sealed class BuiltInSimRig : IDisposable
    {
        public string TempRoot { get; }
        public ConfigurationStore Store { get; }
        public GpsService GpsService { get; }
        public AutoSteerService AutoSteer { get; }
        public ImplementSteerLink Link { get; }
        public ClaudesteerImplementReceiverBridge Bridge { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public GpsSimulationService Simulator { get; }
        public LocalPlane Plane { get; }
        public GpsCycleResult? LastResult { get; private set; }
        public int DisengageCount { get; private set; }
        public string? LastDisengageReason { get; private set; }

        public BuiltInSimRig(
            bool isRealistic,
            double wheelSpeedDegS,
            bool passiveSteerEnabled = true,
            bool implementGpsEnabled = true)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_OffLineCorner_" + Guid.NewGuid().ToString("N"));
            string vehDir = Path.Combine(TempRoot, "Vehicles");
            string toolDir = Path.Combine(TempRoot, "Tools");
            string pairDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehDir);
            Directory.CreateDirectory(toolDir);
            Directory.CreateDirectory(pairDir);

            Store = new ConfigurationStore();
            ConfigureJd8260rAnd1770nt(Store, passiveSteerEnabled, implementGpsEnabled, wheelSpeedDegS);

            var settings = Substitute.For<ISettingsService>();
            settings.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                GpsUpdateRate = 30,
                ImplementGpsEnabled = implementGpsEnabled,
                ImplementSteerEnabled = passiveSteerEnabled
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

            var udp = Substitute.For<IUdpCommunicationService>();
            udp.IsConnected.Returns(true);
            udp.LocalIPAddress.Returns("127.0.0.1");
            udp.GetLocalIpAddresses().Returns(new[] { "127.0.0.1" });

            var guidance = new TrackGuidanceService();
            var toolPos = new ToolPositionService(Store);
            var cov = new CoverageMapService(Store);
            var sec = new SectionControlService(toolPos, cov, Store);
            AutoSteer = new AutoSteerService(guidance, udp, GpsService, Store);
            AutoSteer.SetToolPositionService(toolPos);
            AutoSteer.Start();

            Link = new ImplementSteerLink();
            Bridge = new ClaudesteerImplementReceiverBridge(Link, Store);
            PassiveSteer = new PassiveImplementSteerService(
                Store, cfgService, new FieldService(), Bridge, AutoSteer, NullLogger<PassiveImplementSteerService>.Instance);
            PassiveSteer.Start();

            var ytCreate = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), Store);
            var ytSm = new YouTurnStateMachine(
                ytCreate,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Store),
                NullLogger<YouTurnStateMachine>.Instance,
                Store);

            Pipeline = new GpsPipelineService(
                GpsService, toolPos, guidance, sec, cov, AutoSteer,
                new YouTurnGuidanceService(), ytSm, Substitute.For<IAudioService>(),
                new PipelineIntents(), new GpsHeadingFusionService(Store),
                NullLogger<GpsPipelineService>.Instance, Store, new PositionEstimator(),
                turnPlanner: null, passiveImplementSteerService: PassiveSteer);

            Plane = new LocalPlane(new Wgs84(OriginLat, OriginLon), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetSimulatorEnabled(true);
            Pipeline.SetSimulatorTimeLapse(false);
            Pipeline.SynchronousMode = true;
            Pipeline.CycleCompleted += r =>
            {
                LastResult = r;
                if (r.AutoSteerDisengagedThisCycle)
                {
                    DisengageCount++;
                    LastDisengageReason = r.DisengageReason;
                }
            };
            Pipeline.Start();

            Simulator = new GpsSimulationService(Store)
            {
                IsRealistic = isRealistic
            };
            Simulator.ImplementSentence += (sentence, _) =>
            {
                byte[] bytes = Encoding.ASCII.GetBytes(sentence);
                if (ImplementGpsSentence.TryParse(bytes, out var fix))
                {
                    Link.Heard(fix);
                }
            };
        }

        public void Dispose()
        {
            Pipeline.Stop();
            PassiveSteer.Dispose();
            AutoSteer.Stop();
            GpsService.Stop();
            try
            {
                if (Directory.Exists(TempRoot))
                    Directory.Delete(TempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static void ConfigureJd8260rAnd1770nt(
        ConfigurationStore store,
        bool passiveSteerEnabled,
        bool implementGpsEnabled,
        double wheelSpeedDegS)
    {
        store.ActiveVehicleProfileName = "JD 8260R";
        store.Vehicle.Name = "JD 8260R";
        store.Vehicle.Type = VehicleType.Tractor;
        store.Vehicle.Wheelbase = 3.05;
        store.Vehicle.TrackWidth = 1.93;
        store.Vehicle.AntennaHeight = 3.20;
        store.Vehicle.AntennaPivot = 1.10;
        store.Vehicle.AntennaOffset = 0.0;
        store.Vehicle.HitchLength = 1.40;
        store.Vehicle.MaxSteerAngle = 38.0;
        store.AutoSteer.WheelSpeedDegS = wheelSpeedDegS;
        store.Simulator.Enabled = true;

        store.ActiveToolProfileName = "1770NT 40ft";
        store.Tool.IsToolTrailing = true;
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolFrontFixed = false;
        store.Tool.IsToolTBT = false;
        store.Tool.Width = 12.192;
        store.Tool.Overlap = 0.0;
        store.Tool.Offset = 0.0;
        store.NumSections = 16;
        for (int s = 0; s < 16; s++)
            store.Tool.SetSectionWidth(s, 76.2);
        store.Tool.TrailingHitchLength = 5.0;
        store.Tool.TrailingToolToPivotLength = 0.8;
        store.Tool.IsPassiveSteerEnabled = passiveSteerEnabled;

        store.Connections.IsDualGps = true;
        store.Connections.ImplementGpsEnabled = implementGpsEnabled;
        store.Connections.ImplementGpsAntennaBehindHitch = 5.0;
        store.Connections.ImplementGpsAntennaRight = 0.0;
        store.Connections.ImplementGpsAntennaHeight = 2.0;
        store.Connections.ImplementGpsRollInvert = false;
        store.Connections.ImplementGpsRollZero = 0.0;
        store.Connections.ImplementSteerEnabled = passiveSteerEnabled;

        store.Guidance.IsPurePursuit = true;
        store.Guidance.GoalPointLookAheadHold = 3.0;
        store.Guidance.GoalPointLookAheadMult = 1.5;
        store.Guidance.GoalPointAcquireFactor = 0.9;
        store.Guidance.MinLookAheadDistance = 2.0;
        store.ActiveImplementPairingProfile = null;
    }

    /// <summary>
    /// Builds a straight -> 115 deg right circular arc -> exit straight curve track.
    /// </summary>
    private static (TrackModel Track, double CornerStartS, double CornerEndS, double TotalLenM) BuildSharpCornerTrack(
        double straightLeadM,
        double radiusM,
        double arcAngleDeg,
        double straightExitM)
    {
        const double stepM = 0.5;
        var pts = new List<Vec3>();

        // Lead straight heading north (heading = 0)
        int leadSteps = (int)Math.Round(straightLeadM / stepM);
        for (int i = 0; i < leadSteps; i++)
        {
            pts.Add(new Vec3(0.0, i * stepM, 0.0));
        }

        // Right-hand circular arc centered at (radiusM, straightLeadM)
        double arcRad = arcAngleDeg * DegToRad;
        double arcLen = radiusM * arcRad;
        int arcSteps = Math.Max(4, (int)Math.Round(arcLen / stepM));
        double cx = radiusM;
        double cy = straightLeadM;
        for (int i = 0; i <= arcSteps; i++)
        {
            double ang = arcRad * i / arcSteps;
            double e = cx - radiusM * Math.Cos(ang);
            double n = cy + radiusM * Math.Sin(ang);
            pts.Add(new Vec3(e, n, ang));
        }

        // Exit straight along heading = arcRad
        double endE = cx - radiusM * Math.Cos(arcRad);
        double endN = cy + radiusM * Math.Sin(arcRad);
        double sinH = Math.Sin(arcRad);
        double cosH = Math.Cos(arcRad);
        int exitSteps = (int)Math.Round(straightExitM / stepM);
        for (int i = 1; i <= exitSteps; i++)
        {
            double d = i * stepM;
            pts.Add(new Vec3(endE + sinH * d, endN + cosH * d, arcRad));
        }

        var track = new TrackModel
        {
            Name = string.Create(CultureInfo.InvariantCulture, $"SharpCorner_R{radiusM:F1}_{arcAngleDeg:F0}"),
            Type = TrackType.Curve,
            Points = pts,
            IsClosed = false,
            IsActive = true,
            IsVisible = true
        };

        return (track, straightLeadM, straightLeadM + arcLen, straightLeadM + arcLen + straightExitM);
    }

    private static TrackModel LoadCu166South()
    {
        string path = Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "TestData",
            "ImplementSteer",
            "cu-166-1-south.txt");
        Assert.That(File.Exists(path), Is.True, $"Missing curve fixture: {path}");

        string[] lines = File.ReadAllLines(path);
        string name = lines[0].Trim();
        int count = int.Parse(lines[2].Trim(), CultureInfo.InvariantCulture);
        var pts = new List<Vec3>(count);
        for (int i = 0; i < count; i++)
        {
            string[] parts = lines[3 + i].Split(',');
            double e = double.Parse(parts[0], CultureInfo.InvariantCulture);
            double n = double.Parse(parts[1], CultureInfo.InvariantCulture);
            double h = double.Parse(parts[2], CultureInfo.InvariantCulture);
            pts.Add(new Vec3(e, n, h));
        }

        return new TrackModel
        {
            Name = name,
            Type = TrackType.Curve,
            Points = pts,
            IsClosed = false,
            IsActive = true,
            IsVisible = true
        };
    }

    private static RunMetrics RunTrackScenario(
        string label,
        TrackModel track,
        int passNumber,
        double startRawStationM,
        double endRawStationM,
        double cornerStartS,
        double cornerEndS,
        bool isRealistic,
        double wheelSpeedDegS,
        double initialLateralOffsetM,
        double initialHeadingOffsetDeg,
        bool preArticulateRight,
        bool rampSpeedLikeVideo,
        double steadySpeedMs,
        bool driveReverseAlongTrack = false,
        bool printTrace = false,
        double nudgeOffsetM = 0.0)
    {
        using var rig = new BuiltInSimRig(isRealistic, wheelSpeedDegS);
        double widthMinusOverlap = rig.Store.ActualToolWidth - rig.Store.Tool.Overlap;
        double passOffsetM = PassGeometry.Offset(track, passNumber, widthMinusOverlap, nudgeOffsetM, 0.0);
        double uTurnRadius = rig.Store.Guidance.UTurnRadius;

        List<Vec3> passPts;
        if (Math.Abs(passOffsetM) < 0.01)
        {
            passPts = CurveProcessing.ExtendCurveEnds(track.Points);
        }
        else
        {
            var passInfo = CurveProcessing.CurvePass(track.Points, passOffsetM, closed: false, uTurnRadius);
            passPts = CurveProcessing.ExtendPass(passInfo);
        }

        if (driveReverseAlongTrack)
        {
            passPts = passPts.AsEnumerable().Reverse().Select(p =>
                new Vec3(p.Easting, p.Northing, ImplementJointGeometry.NormalizeAngle(p.Heading + Math.PI))).ToList();
        }

        var preview = GuidanceLinePreview.FromCurve(passPts, isClosed: false);
        var rawPreview = GuidanceLinePreview.FromCurve(track.Points, isClosed: false);

        double startEvalS = Math.Clamp(startRawStationM, 1.0, Math.Max(1.0, rawPreview.TotalLengthM - 5.0));
        var rawStart = rawPreview.SampleAtTravelStation(startEvalS);
        var passStartProj = preview.Project(rawStart.Easting, rawStart.Northing, hintSegmentIndex: -1);
        double startPassS = passStartProj.StationM;
        var startSample = preview.SampleAtTravelStation(startPassS);

        // Place tractor off-line by initialLateralOffsetM (negative = left of path heading)
        double rightE = Math.Cos(startSample.HeadingRad);
        double rightN = -Math.Sin(startSample.HeadingRad);
        double initE = startSample.Easting + rightE * initialLateralOffsetM;
        double initN = startSample.Northing + rightN * initialLateralOffsetM;
        double initH = ImplementJointGeometry.NormalizeAngle(startSample.HeadingRad + initialHeadingOffsetDeg * DegToRad);

        // If pre-articulating (~34 deg like the recording), roll a right-turn jog from further left
        // heading toward Pass 0 so the rig finishes inside Pass 0 (-150..-205 in), art ≈ 30-34 deg,
        // and free-drive lookahead stays on Pass 0 rather than jumping to Pass -1.
        if (preArticulateRight)
        {
            double backDist = 5.5;
            double jogStartHeading = startSample.HeadingRad - 0.20;
            initE = startSample.Easting + rightE * (initialLateralOffsetM + 0.6) - Math.Sin(jogStartHeading) * backDist;
            initN = startSample.Northing + rightN * (initialLateralOffsetM + 0.6) - Math.Cos(jogStartHeading) * backDist;
            initH = ImplementJointGeometry.NormalizeAngle(jogStartHeading);
        }

        var startWgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(initN, initE));
        rig.Simulator.Initialize(startWgs);
        rig.Simulator.SetHeading(initH);
        rig.Simulator.StepDistance = 0.0;

        rig.Pipeline.SetActiveTrack(track, passNumber, nudgeOffsetM);

        double simTimeSec = 0.0;
        long baseEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        double steerCmdDeg = preArticulateRight ? 35.0 : 0.0;
        double lastWheelDeg = 0.0;
        double curSpeedMs = 0.0;

        void FeedTick(double dtSec, double speedMs)
        {
            curSpeedMs = speedMs;
            rig.Simulator.StepDistance = speedMs * GpsSimulationService.StepSeconds;
            simTimeSec += dtSec;
            GpsData? capturedGps = null;
            void OnUpdated(object? s, GpsSimulationEventArgs e)
            {
                var d = e.Data;
                lastWheelDeg = d.SteerAngleDegrees;
                var local = rig.Plane.ConvertWgs84ToGeoCoord(d.Position);
                capturedGps = new GpsData
                {
                    CurrentPosition = new Position
                    {
                        Latitude = d.Position.Latitude,
                        Longitude = d.Position.Longitude,
                        Altitude = d.Altitude,
                        Easting = local.Easting,
                        Northing = local.Northing,
                        Heading = d.HeadingDegrees,
                        Speed = d.SpeedKmh / 3.6
                    },
                    IsValid = true,
                    FixQuality = 4,
                    SatellitesInUse = d.SatellitesTracked,
                    Hdop = d.Hdop,
                    DifferentialAge = 0.0,
                    HasDualHeading = true,
                    ImuHeading = d.HeadingDegrees,
                    ImuYawRate = d.YawRateDegS,
                    ImuValid = true,
                    ImuRoll = d.RollDegrees,
                    ImuPitch = d.PitchDegrees,
                    RollValid = true,
                    SimulatorWheelDeg = d.SteerAngleDegrees,
                    SentenceType = GpsSentenceType.Simulator,
                    Timestamp = Clock.Current.Now,
                    UtcEpochMs = baseEpochMs + (long)Math.Round(simTimeSec * 1000.0),
                    MotionTimestamp = 0
                };
            }

            rig.Simulator.GpsDataUpdated += OnUpdated;
            try
            {
                rig.Simulator.Tick(steerCmdDeg, dtSec);
            }
            finally
            {
                rig.Simulator.GpsDataUpdated -= OnUpdated;
            }

            if (capturedGps != null)
            {
                rig.GpsService.UpdateGpsData(capturedGps);
                if (rig.LastResult?.Guidance.HasGuidance == true)
                {
                    steerCmdDeg = rig.LastResult.Guidance.SteerAngle;
                }
            }
        }

        if (preArticulateRight)
        {
            // Drive a short slow right turn (~6 m) to build ~30-35 deg hitch articulation like the video
            int jogSteps = (int)Math.Round(5.2 / (1.0 * SimDtSec));
            for (int i = 0; i < jogSteps; i++)
            {
                steerCmdDeg = 35.0;
                FeedTick(SimDtSec, 1.0);
                var snap = rig.PassiveSteer.CurrentEstimatorSnapshot;
                if (snap.IsValid && Math.Abs(snap.HitchJointAngleDeg) >= 34.0)
                    break;
            }
            // Brief stop to settle before engaging AutoSteer
            for (int i = 0; i < 6; i++)
            {
                steerCmdDeg = 35.0;
                FeedTick(SimDtSec, 0.0);
            }
        }
        else
        {
            // Prime 10 ticks at target speed (or gentle roll) so estimator & implement GPS initialize cleanly
            double primeSpeed = rampSpeedLikeVideo ? 0.13 : steadySpeedMs;
            for (int i = 0; i < 10; i++)
            {
                FeedTick(SimDtSec, primeSpeed);
            }
        }

        var engageSnap = rig.PassiveSteer.CurrentEstimatorSnapshot;
        double engageArtDeg = engageSnap.IsValid ? engageSnap.HitchJointAngleDeg : 0.0;
        var engagePivot = rig.Plane.ConvertWgs84ToGeoCoord(rig.Simulator.CurrentPosition);
        var engageProj = preview.Project(engagePivot.Easting, engagePivot.Northing, hintSegmentIndex: -1);
        double engageStartPassS = engageProj.StationM;

        // Calculate actual initial WP offset sign for excursion & overshoot tracking
        double initWpSignedM = engageProj.SignedCrossTrackM;
        if (isRealistic && rig.Simulator.Realistic?.Rig is { } initDynRig && rig.Simulator.Realistic.Plane is { } initRealPlane)
        {
            var wp = initDynRig.WorkingPoint;
            var wpWgs = initRealPlane.ConvertGeoCoordToWgs84(new GeoCoord(wp.N, wp.E));
            var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
            initWpSignedM = preview.Project(wpLocal.Easting, wpLocal.Northing, hintSegmentIndex: -1).SignedCrossTrackM;
        }
        else if (engageSnap.IsValid)
        {
            initWpSignedM = preview.Project(engageSnap.WorkingPointE, engageSnap.WorkingPointN, hintSegmentIndex: -1).SignedCrossTrackM;
        }
        double initSign = initWpSignedM >= 0.0 ? 1.0 : -1.0;

        if (printTrace)
        {
            TestContext.Out.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[ENGAGE] {label}: wpXte={initWpSignedM / MetersPerInch:F1}in trXte={engageProj.SignedCrossTrackM / MetersPerInch:F1}in art={engageArtDeg:F1}deg whl={lastWheelDeg:F1}deg passS={engageStartPassS:F1}m"));
        }

        double engageSimTime = simTimeSec;
        rig.Pipeline.SetAutoSteerEngaged(true);

        var passStations = new List<double>();
        var wpXtesAbs = new List<double>();
        var wpXtesSigned = new List<double>();
        var dists = new List<double>();
        var times = new List<double>();
        var solveMsList = new List<double>();

        double maxArtDeg = Math.Abs(engageArtDeg);
        double maxCmdDeg = 0.0;
        double maxWheelDeg = 0.0;
        double minEta = 10.0;
        double finalEta = 1.0;
        double totalDist = 0.0;
        double maxOutwardExcursionM = 0.0;
        double maxOvershootM = 0.0;
        double maxTractorOvershootM = 0.0;
        double steerAwayTimeSec = 0.0;
        double? prevE = null, prevN = null;
        int segHintW = -1, segHintT = -1;
        int steps = 0;

        double cornerStartPassS = preview.Project(
            rawPreview.SampleAtTravelStation(cornerStartS).Easting,
            rawPreview.SampleAtTravelStation(cornerStartS).Northing,
            hintSegmentIndex: -1).StationM;
        double cornerEndPassS = preview.Project(
            rawPreview.SampleAtTravelStation(cornerEndS).Easting,
            rawPreview.SampleAtTravelStation(cornerEndS).Northing,
            hintSegmentIndex: -1).StationM;
        double endPassS = preview.Project(
            rawPreview.SampleAtTravelStation(Math.Min(endRawStationM, rawPreview.TotalLengthM - 2.0)).Easting,
            rawPreview.SampleAtTravelStation(Math.Min(endRawStationM, rawPreview.TotalLengthM - 2.0)).Northing,
            hintSegmentIndex: -1).StationM;
        if (cornerStartPassS > cornerEndPassS)
        {
            (cornerStartPassS, cornerEndPassS) = (cornerEndPassS, cornerStartPassS);
        }

        double expectedRunLen = Math.Max(40.0, endPassS - engageStartPassS + 10.0);
        int maxSteps = (int)Math.Ceiling(expectedRunLen / (Math.Max(1.0, steadySpeedMs) * SimDtSec)) + 1500;
        double lastTraceT = -1.0;

        for (int i = 0; i < maxSteps; i++)
        {
            double tSinceEngage = simTimeSec - engageSimTime;
            double speedMs;
            if (rampSpeedLikeVideo)
            {
                // Match recording timeline: ~0.3 mph -> 1.6 mph -> 3.1 mph -> 4.0 mph
                if (tSinceEngage < 1.5) speedMs = 0.13 + (0.715 - 0.13) * (tSinceEngage / 1.5);
                else if (tSinceEngage < 10.0) speedMs = 0.715;
                else if (tSinceEngage < 15.0) speedMs = 0.715 + (steadySpeedMs - 0.715) * ((tSinceEngage - 10.0) / 5.0);
                else speedMs = steadySpeedMs;
            }
            else
            {
                speedMs = steadySpeedMs;
            }

            FeedTick(SimDtSec, speedMs);
            steps++;

            var pivotLocal = rig.Plane.ConvertWgs84ToGeoCoord(rig.Simulator.CurrentPosition);
            double trE = pivotLocal.Easting;
            double trN = pivotLocal.Northing;
            if (prevE.HasValue && prevN.HasValue)
            {
                totalDist += Math.Sqrt((trE - prevE.Value) * (trE - prevE.Value) + (trN - prevN.Value) * (trN - prevN.Value));
            }
            prevE = trE;
            prevN = trN;

            var trProj = preview.Project(trE, trN, segHintT, localWindowSegments: 30);
            segHintT = trProj.SegmentIndex;
            double trXteSigned = trProj.SignedCrossTrackM;

            double wpXteSignedM = trXteSigned;
            if (isRealistic && rig.Simulator.Realistic?.Rig is { } dynRig && rig.Simulator.Realistic.Plane is { } realPlane)
            {
                var wp = dynRig.WorkingPoint;
                var wpWgs = realPlane.ConvertGeoCoordToWgs84(new GeoCoord(wp.N, wp.E));
                var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
                var wpProj = preview.Project(wpLocal.Easting, wpLocal.Northing, segHintW, localWindowSegments: 30);
                segHintW = wpProj.SegmentIndex;
                wpXteSignedM = wpProj.SignedCrossTrackM;
            }
            else if (rig.Simulator.ImplementGps is { } simImpl && simImpl.Plane is { } implPlane && double.IsFinite(simImpl.Working.E))
            {
                var wpWgs = implPlane.ConvertGeoCoordToWgs84(new GeoCoord(simImpl.Working.N, simImpl.Working.E));
                var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
                var wpProj = preview.Project(wpLocal.Easting, wpLocal.Northing, segHintW, localWindowSegments: 30);
                segHintW = wpProj.SegmentIndex;
                wpXteSignedM = wpProj.SignedCrossTrackM;
            }
            else if (rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } snap)
            {
                var wpProj = preview.Project(snap.WorkingPointE, snap.WorkingPointN, segHintW, localWindowSegments: 30);
                segHintW = wpProj.SegmentIndex;
                wpXteSignedM = wpProj.SignedCrossTrackM;
            }

            double absWp = Math.Abs(wpXteSignedM);
            double curEta = 1.0;
            double curArt = 0.0;
            if (rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } es)
            {
                curArt = es.HitchJointAngleDeg;
                if (Math.Abs(curArt) > maxArtDeg) maxArtDeg = Math.Abs(curArt);
                curEta = es.SteeringEfficiencyEta;
                if (curEta < minEta) minEta = curEta;
                finalEta = curEta;
            }

            var mpcRes = rig.PassiveSteer.LastMpcResult;
            if (mpcRes.IsValid)
            {
                solveMsList.Add(mpcRes.SolveTimeMs);
            }

            if (Math.Abs(steerCmdDeg) > maxCmdDeg) maxCmdDeg = Math.Abs(steerCmdDeg);
            if (Math.Abs(lastWheelDeg) > maxWheelDeg) maxWheelDeg = Math.Abs(lastWheelDeg);

            // Excursion past initial offset & overshoot past 0
            double signedAlongInit = wpXteSignedM * initSign;
            double initAbs = Math.Abs(initWpSignedM);
            if (signedAlongInit > initAbs)
            {
                double exc = signedAlongInit - initAbs;
                if (exc > maxOutwardExcursionM) maxOutwardExcursionM = exc;
            }
            if (signedAlongInit < 0.0 && Math.Abs(signedAlongInit) > maxOvershootM)
            {
                maxOvershootM = Math.Abs(signedAlongInit);
            }
            double trSignedAlongInit = trXteSigned * initSign;
            if (trSignedAlongInit < 0.0 && Math.Abs(trSignedAlongInit) > maxTractorOvershootM)
            {
                maxTractorOvershootM = Math.Abs(trSignedAlongInit);
            }
            // Steering away means commanding steer in same sign as cross-track (right=+ for right-of-line)
            if (signedAlongInit > 0.30 && (steerCmdDeg * initSign) > 2.0)
            {
                steerAwayTimeSec += SimDtSec;
            }

            passStations.Add(trProj.StationM);
            wpXtesAbs.Add(absWp);
            wpXtesSigned.Add(wpXteSignedM);
            dists.Add(totalDist);
            times.Add(simTimeSec - engageSimTime);

            if (printTrace && (tSinceEngage - lastTraceT >= 1.0 || i == 0))
            {
                lastTraceT = tSinceEngage;
                double mph = curSpeedMs / 0.44704;
                TestContext.Out.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  t={tSinceEngage,5:F1}s d={totalDist,5:F1}m s={trProj.StationM,5:F1}m v={mph,3:F1}mph | wp={wpXteSignedM / MetersPerInch,6:F1}in tr={trXteSigned / MetersPerInch,6:F1}in ref={mpcRes.LeadInReferenceOffsetM / MetersPerInch,6:F1}in acq={(mpcRes.AcquisitionPhase == PassAcquisitionPhase.Acquiring ? 'A' : 'P')} | cmd={steerCmdDeg,5:F1} whl={lastWheelDeg,5:F1} art={curArt,5:F1} eta={curEta:F2} int={mpcRes.OffsetIntegratorBiasM / MetersPerInch,5:F2}in"));
            }

            if (rig.DisengageCount > 0)
            {
                TestContext.Out.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"    [DIS] step={i} d={totalDist:F1}m s={trProj.StationM:F1}m art={curArt:F1}deg eta={curEta:F2} reason={rig.LastDisengageReason}"));
                break;
            }

            if (trProj.StationM >= endPassS || trProj.IsPastOpenEnd)
            {
                break;
            }
        }

        // Compute acquisition distances/times (first index where |wpXte| stays <= threshold for next 30 ticks)
        double FindAcq(double threshM, out double acqTimeSec)
        {
            for (int i = 0; i < wpXtesAbs.Count; i++)
            {
                if (wpXtesAbs[i] <= threshM)
                {
                    bool held = true;
                    int checkEnd = Math.Min(wpXtesAbs.Count, i + 30);
                    for (int k = i; k < checkEnd; k++)
                    {
                        if (wpXtesAbs[k] > threshM * 1.5) { held = false; break; }
                    }
                    if (held)
                    {
                        acqTimeSec = times[i];
                        return dists[i];
                    }
                }
            }
            acqTimeSec = double.PositiveInfinity;
            return double.PositiveInfinity;
        }

        double acqDist4In = FindAcq(4.0 * MetersPerInch, out double acqTime4In);
        double acqDist2In = FindAcq(2.0 * MetersPerInch, out double acqTime2In);

        // Corner + exit window: from cornerStartPassS - 5 m through endPassS
        var ceWp = new List<double>();
        var ceSt = new List<double>();
        for (int i = 0; i < wpXtesAbs.Count; i++)
        {
            if (passStations[i] >= cornerStartPassS - 5.0 && passStations[i] <= endPassS)
            {
                ceWp.Add(wpXtesAbs[i]);
                ceSt.Add(passStations[i]);
            }
        }
        if (ceWp.Count == 0)
        {
            ceWp.AddRange(wpXtesAbs);
            ceSt.AddRange(passStations);
        }

        // Exit tail window: last 25 m of exit straight
        var tailWp = new List<double>();
        for (int i = 0; i < wpXtesAbs.Count; i++)
        {
            if (passStations[i] >= Math.Max(cornerEndPassS + 15.0, endPassS - 25.0) && passStations[i] <= endPassS)
            {
                tailWp.Add(wpXtesAbs[i]);
            }
        }

        var sortedCe = ceWp.OrderBy(x => x).ToList();
        static double Pct(List<double> sorted, double q)
        {
            int idx = Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1);
            return sorted[idx];
        }
        static double Rms(List<double> xs) => Math.Sqrt(xs.Sum(x => x * x) / Math.Max(1, xs.Count));

        double maxCe = 0.0, maxCeS = 0.0;
        for (int i = 0; i < ceWp.Count; i++)
        {
            if (ceWp[i] > maxCe) { maxCe = ceWp[i]; maxCeS = ceSt[i]; }
        }

        double pct2 = 100.0 * ceWp.Count(x => x <= 2.0 * MetersPerInch) / Math.Max(1, ceWp.Count);
        double pct3 = 100.0 * ceWp.Count(x => x <= 3.0 * MetersPerInch) / Math.Max(1, ceWp.Count);

        var m = new RunMetrics(
            Label: label,
            AcqDist4InM: acqDist4In,
            AcqTime4InSec: acqTime4In,
            AcqDist2InM: acqDist2In,
            AcqTime2InSec: acqTime2In,
            MaxOutwardExcursionIn: maxOutwardExcursionM / MetersPerInch,
            SteerAwayDurationSec: steerAwayTimeSec,
            MaxOvershootPastZeroIn: maxOvershootM / MetersPerInch,
            MaxTractorOvershootPastZeroIn: maxTractorOvershootM / MetersPerInch,
            MaxArticulationDeg: maxArtDeg,
            CornerExitPctWithin2In: pct2,
            CornerExitPctWithin3In: pct3,
            CornerExitRmsWpXteIn: Rms(ceWp) / MetersPerInch,
            CornerExitP95WpXteIn: Pct(sortedCe, 0.95) / MetersPerInch,
            CornerExitMaxWpXteIn: maxCe / MetersPerInch,
            CornerExitMaxStationM: maxCeS,
            ExitTailMeanWpXteIn: tailWp.Count > 0 ? tailWp.Average() / MetersPerInch : 0.0,
            ExitTailMaxWpXteIn: tailWp.Count > 0 ? tailWp.Max() / MetersPerInch : 0.0,
            MaxCmdDeg: maxCmdDeg,
            MaxWheelDeg: maxWheelDeg,
            MinEta: minEta > 5.0 ? 1.0 : minEta,
            FinalEta: finalEta,
            MeanSolveMs: solveMsList.Count > 0 ? solveMsList.Average() : 0.0,
            MaxSolveMs: solveMsList.Count > 0 ? solveMsList.Max() : 0.0,
            DisengageCount: rig.DisengageCount,
            LastDisengageReason: rig.LastDisengageReason,
            TotalDistanceM: totalDist,
            StepCount: steps);

        TestContext.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[SIM] {m.Label,-36} | acq4={m.AcqDist4InM,5:F1}m/{m.AcqTime4InSec,4:F1}s acq2={m.AcqDist2InM,5:F1}m | exc={m.MaxOutwardExcursionIn,4:F1}in away={m.SteerAwayDurationSec,4:F1}s ov={m.MaxOvershootPastZeroIn,4:F1}in trOv={m.MaxTractorOvershootPastZeroIn,5:F1}in | CE: <=2in={m.CornerExitPctWithin2In,5:F1}% <=3in={m.CornerExitPctWithin3In,5:F1}% rms={m.CornerExitRmsWpXteIn,4:F2}in p95={m.CornerExitP95WpXteIn,4:F2}in max={m.CornerExitMaxWpXteIn,5:F2}in@{m.CornerExitMaxStationM:F0}m | tail={m.ExitTailMeanWpXteIn,4:F2}/{m.ExitTailMaxWpXteIn,4:F2}in | cmd={m.MaxCmdDeg,4:F1} whl={m.MaxWheelDeg,4:F1} art={m.MaxArticulationDeg,4:F1} eta={m.MinEta:F2}->{m.FinalEta:F2} solve={m.MeanSolveMs:F2}/{m.MaxSolveMs:F2}ms dis={m.DisengageCount}"));

        return m;
    }

    [Test]
    public void BaselineDiagnostics_VideoScenarioAndAdjacentCases()
    {
        var (corner85, c85Start, c85End, c85Len) = BuildSharpCornerTrack(55.0, 8.5, 115.0, 70.0);
        var (corner100, c100Start, c100End, c100Len) = BuildSharpCornerTrack(55.0, 10.0, 115.0, 70.0);
        var cu166 = LoadCu166South();

        var results = new List<RunMetrics>
        {
            // 1. Video-exact scenario (R=8.5m and R=10m, Realistic & Flat, ws=0(15) and ws=25)
            RunTrackScenario("Video R8.5 Real ws15 ramp4", corner85, 0, 13.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 0.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: -10.0,
                preArticulateRight: true, rampSpeedLikeVideo: true, steadySpeedMs: Speed4MphMs, printTrace: true),

            RunTrackScenario("Video R8.5 Real ws25 ramp4", corner85, 0, 13.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: -10.0,
                preArticulateRight: true, rampSpeedLikeVideo: true, steadySpeedMs: Speed4MphMs),

            RunTrackScenario("Video R8.5 Flat ws15 ramp4", corner85, 0, 13.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: false, wheelSpeedDegS: 0.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: -10.0,
                preArticulateRight: true, rampSpeedLikeVideo: true, steadySpeedMs: Speed4MphMs),

            RunTrackScenario("Video R10 Real ws15 ramp4", corner100, 0, 13.0, c100Len - 5.0, c100Start, c100End,
                isRealistic: true, wheelSpeedDegS: 0.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: -10.0,
                preArticulateRight: true, rampSpeedLikeVideo: true, steadySpeedMs: Speed4MphMs),

            // 2. Wide parallel & angled off-line into R=8.5m corner (4 mph and 6 mph, Realistic)
            RunTrackScenario("Wide -5.5m 0deg R8.5 Real 4mph", corner85, 0, 10.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs),

            RunTrackScenario("Wide -5.5m 0deg R8.5 Real 6mph", corner85, 0, 10.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed6MphMs),

            RunTrackScenario("AngToward -5.5m +20 R8.5 Real 4", corner85, 0, 10.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: 20.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs),

            RunTrackScenario("AngAway -4.0m -15 R8.5 Real 4", corner85, 0, 10.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -4.0, initialHeadingOffsetDeg: -15.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs),

            // 3. On-line entry into R=8.5m corner (isolate corner tracking)
            RunTrackScenario("OnLine R8.5 Real ws25 4mph", corner85, 0, 20.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: 0.0, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs),

            RunTrackScenario("OnLine R8.5 Real ws25 6mph", corner85, 0, 20.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: 0.0, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed6MphMs),

            RunTrackScenario("OnLine R8.5 Flat ws25 4mph", corner85, 0, 20.0, c85Len - 5.0, c85Start, c85End,
                isRealistic: false, wheelSpeedDegS: 25.0, initialLateralOffsetM: 0.0, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs),

            // 4. Cu 166.1 South Pass 2R (fwd & rev) starting off-line before sharpest bend
            RunTrackScenario("Cu166 Pass2R Fwd -4.0m Real 4mph", cu166, 2, 560.0, 740.0, 620.0, 690.0,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -4.0, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs),

            RunTrackScenario("Cu166 Pass2R Rev -5.5m Real 4mph", cu166, 2, 740.0, 560.0, 620.0, 690.0,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: 0.0,
                preArticulateRight: false, rampSpeedLikeVideo: false, steadySpeedMs: Speed4MphMs,
                driveReverseAlongTrack: true),

            // 5. Steep approach toward Cu166 Pass 2R (-5.5 m off-line, angled +50° toward the line, 2.5 -> 4.3 mph)
            RunTrackScenario("Cu166 Pass2R Steep -5.5m +50deg", cu166, 2, 560.0, 740.0, 620.0, 690.0,
                isRealistic: true, wheelSpeedDegS: 25.0, initialLateralOffsetM: -5.5, initialHeadingOffsetDeg: 50.0,
                preArticulateRight: false, rampSpeedLikeVideo: true, steadySpeedMs: 1.922, printTrace: true),
        };

        // Tighten assertions matching measured closed-loop performance with clean headroom
        foreach (var m in results)
        {
            Assert.That(m.DisengageCount, Is.EqualTo(0), $"{m.Label} disengaged: {m.LastDisengageReason}");
            Assert.That(m.MaxArticulationDeg, Is.LessThan(48.0), $"{m.Label} excessive articulation: {m.MaxArticulationDeg:F1} deg");
            Assert.That(m.MeanSolveMs, Is.LessThan(2.0), $"{m.Label} mean solve time {m.MeanSolveMs:F2} ms exceeded 2.0 ms");
            Assert.That(m.ExitTailMeanWpXteIn, Is.LessThanOrEqualTo(1.50),
                $"{m.Label} exit tail mean XTE {m.ExitTailMeanWpXteIn:F2} in exceeded 1.50 in");

            if (m.Label.Contains("Cu166 Pass2R Steep"))
            {
                Assert.That(m.MaxOutwardExcursionIn, Is.LessThan(2.0),
                    $"{m.Label} outward excursion {m.MaxOutwardExcursionIn:F1} in too large");
                Assert.That(m.AcqDist4InM, Is.LessThanOrEqualTo(32.0),
                    $"{m.Label} acquisition to 4 in took {m.AcqDist4InM:F1} m");
                Assert.That(m.MaxTractorOvershootPastZeroIn, Is.GreaterThan(4.0),
                    $"{m.Label} tractor overshoot {m.MaxTractorOvershootPastZeroIn:F1} in too small");
                Assert.That(m.CornerExitRmsWpXteIn, Is.LessThanOrEqualTo(2.0),
                    $"{m.Label} RMS {m.CornerExitRmsWpXteIn:F2} in");
                continue;
            }

            if (!m.Label.StartsWith("OnLine", StringComparison.Ordinal))
            {
                double maxAcq4M = m.Label.Contains("Cu166 Pass2R Fwd") ? 40.0 : 37.0;
                Assert.That(m.AcqDist4InM, Is.LessThanOrEqualTo(maxAcq4M),
                    $"{m.Label} acquisition to 4 in took {m.AcqDist4InM:F1} m (limit {maxAcq4M:F1} m)");
            }

            if (m.Label.Contains("Cu166 Pass2R Rev"))
            {
                Assert.That(m.CornerExitRmsWpXteIn, Is.LessThanOrEqualTo(1.50), $"{m.Label} RMS {m.CornerExitRmsWpXteIn:F2} in");
                Assert.That(m.CornerExitMaxWpXteIn, Is.LessThanOrEqualTo(4.00), $"{m.Label} max {m.CornerExitMaxWpXteIn:F2} in");
            }
            else if (m.Label.Contains("Cu166 Pass2R Fwd"))
            {
                Assert.That(m.CornerExitRmsWpXteIn, Is.LessThanOrEqualTo(3.00), $"{m.Label} RMS {m.CornerExitRmsWpXteIn:F2} in");
                Assert.That(m.CornerExitPctWithin2In, Is.GreaterThanOrEqualTo(85.0), $"{m.Label} <=2in {m.CornerExitPctWithin2In:F1}%");
            }
            else if (m.Label.Contains("6mph"))
            {
                Assert.That(m.CornerExitRmsWpXteIn, Is.LessThanOrEqualTo(3.80), $"{m.Label} RMS {m.CornerExitRmsWpXteIn:F2} in");
                Assert.That(m.CornerExitMaxWpXteIn, Is.LessThanOrEqualTo(9.00), $"{m.Label} max {m.CornerExitMaxWpXteIn:F2} in");
            }
            else if (m.Label.Contains("Flat"))
            {
                Assert.That(m.CornerExitRmsWpXteIn, Is.LessThanOrEqualTo(2.00), $"{m.Label} RMS {m.CornerExitRmsWpXteIn:F2} in");
                Assert.That(m.CornerExitMaxWpXteIn, Is.LessThanOrEqualTo(6.00), $"{m.Label} max {m.CornerExitMaxWpXteIn:F2} in");
                Assert.That(m.CornerExitPctWithin2In, Is.GreaterThanOrEqualTo(80.0), $"{m.Label} <=2in {m.CornerExitPctWithin2In:F1}%");
            }
            else
            {
                Assert.That(m.CornerExitRmsWpXteIn, Is.LessThanOrEqualTo(3.20), $"{m.Label} RMS {m.CornerExitRmsWpXteIn:F2} in");
                Assert.That(m.CornerExitMaxWpXteIn, Is.LessThanOrEqualTo(6.50), $"{m.Label} max {m.CornerExitMaxWpXteIn:F2} in");
            }
        }
    }
}
