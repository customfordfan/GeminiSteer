// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// Closed-loop built-in simulator diagnostics and verification tests driving a John Deere 8260R
/// with a 40 ft (12.192 m) 1770NT trailing planter along the recorded curve line
/// "Cu 166.1°  South" (~1480 m, sharp bends down to R ~ 9.1 m at s ~ 646 m).
/// </summary>
[TestFixture]
[NonParallelizable]
public class Cu166SouthBuiltInSimTests
{
    private const double OriginLat = 41.2565;
    private const double OriginLon = -95.4123;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double MetersPerInch = 0.0254;
    private const double Speed6MphMs = 2.68224;
    private const double Speed8MphMs = 3.57632;
    private const double SimDtSec = 1.0 / 30.0;

    private static readonly (string Name, double StartS, double EndS)[] BendWindows =
    [
        ("B1  R=26.5m", 200.0, 250.0),
        ("B2  R=14.4m", 300.0, 350.0),
        ("B3  R=17.0m", 400.0, 455.0),
        ("B4  R=22.3m", 505.0, 545.0),
        ("B5* R= 9.1m", 620.0, 690.0),
        ("B6  R=26.5m", 775.0, 820.0),
        ("B7  R=12.3m", 905.0, 945.0),
        ("B8  R=15.1m", 995.0, 1040.0),
        ("B9  R=11.3m", 1060.0, 1115.0),
        ("B10 R=28.9m", 1150.0, 1195.0),
    ];

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir) : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir) : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }

    private sealed record BendStats(
        string Name,
        double StartS,
        double EndS,
        double PeakWpXteM,
        double PeakStationM,
        double PeakCmdDeg,
        double PeakWheelDeg,
        double MinEta,
        int Samples);

    private sealed record RunMetrics(
        string Label,
        double PctWithin2In,
        double SteadyRmsWpXteM,
        double SteadyP50WpXteM,
        double SteadyP90WpXteM,
        double SteadyP95WpXteM,
        double SteadyMaxWpXteM,
        double SteadyMaxStationM,
        double SteadyRmsTractorXteM,
        double SteadyMaxTractorXteM,
        double MaxCmdDeg,
        double MaxWheelDeg,
        double MaxArticulationDeg,
        double MinEta,
        double FinalEta,
        double MeanSolveMs,
        double MaxSolveMs,
        int DisengageCount,
        string? LastDisengageReason,
        double TotalDistanceM,
        int StepCount,
        IReadOnlyList<BendStats> Bends);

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
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Cu166_" + Guid.NewGuid().ToString("N"));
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

    private static (double E, double N, double HeadingRad, double HeadingDeg) SampleAlongCurve(
        IReadOnlyList<Vec3> pts,
        double targetStationM)
    {
        double s = 0.0;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double de = pts[i + 1].Easting - pts[i].Easting;
            double dn = pts[i + 1].Northing - pts[i].Northing;
            double ds = Math.Sqrt(de * de + dn * dn);
            if (s + ds >= targetStationM || i == pts.Count - 2)
            {
                double t = ds > 1e-9 ? Math.Clamp((targetStationM - s) / ds, 0.0, 1.0) : 0.0;
                double e = pts[i].Easting + de * t;
                double n = pts[i].Northing + dn * t;
                double hRad = Math.Atan2(de, dn);
                return (e, n, hRad, hRad * RadToDeg);
            }
            s += ds;
        }
        return (pts[0].Easting, pts[0].Northing, pts[0].Heading, pts[0].Heading * RadToDeg);
    }

    private static void InspectOffsetPassGeometry(IReadOnlyList<Vec3> pass0Pts, GuidanceLinePreview preview)
    {
        double maxAbsK = 0.0;
        double maxKS = 0.0;
        double totalLen = 0.0;
        int reversals = 0;
        double prevDot = 1.0;
        double prevDe = 0.0, prevDn = 1.0;
        for (int i = 0; i < pass0Pts.Count - 1; i++)
        {
            double de = pass0Pts[i + 1].Easting - pass0Pts[i].Easting;
            double dn = pass0Pts[i + 1].Northing - pass0Pts[i].Northing;
            double ds = Math.Sqrt(de * de + dn * dn);
            if (ds > 1e-6)
            {
                double ux = de / ds;
                double uy = dn / ds;
                if (i > 0)
                {
                    double dot = ux * prevDe + uy * prevDn;
                    if (dot < 0.0) reversals++;
                    prevDot = dot;
                }
                prevDe = ux;
                prevDn = uy;
            }
            totalLen += ds;
            var sample = preview.SampleAtTravelStation(totalLen);
            if (Math.Abs(sample.CurvatureInvM) > maxAbsK)
            {
                maxAbsK = Math.Abs(sample.CurvatureInvM);
                maxKS = totalLen;
            }
        }
        TestContext.Out.WriteLine(
            $"[PASS0] pts={pass0Pts.Count} len={totalLen:F1}m reversals={reversals} previewMaxK={maxAbsK:F4} (R={1.0 / Math.Max(1e-6, maxAbsK):F1}m) at s={maxKS:F1}m");
    }

    private static RunMetrics RunScenario(
        string label,
        bool isRealistic,
        double wheelSpeedDegS,
        double speedMs,
        bool driveExactCenterline = false,
        bool passiveSteerEnabled = true,
        bool implementGpsEnabled = true)
    {
        using var rig = new BuiltInSimRig(isRealistic, wheelSpeedDegS, passiveSteerEnabled, implementGpsEnabled);
        var track = LoadCu166South();
        double widthMinusOverlap = rig.Store.ActualToolWidth - rig.Store.Tool.Overlap;
        double basePass0OffsetM = PassGeometry.Offset(track, 0, widthMinusOverlap, 0.0, 0.0);
        double nudgeOffsetM = driveExactCenterline ? -basePass0OffsetM : 0.0;
        double pass0OffsetM = PassGeometry.Offset(track, 0, widthMinusOverlap, nudgeOffsetM, 0.0);
        double uTurnRadius = rig.Store.Guidance.UTurnRadius;
        List<Vec3> pass0Pts;
        if (Math.Abs(pass0OffsetM) < 0.01)
        {
            pass0Pts = CurveProcessing.ExtendCurveEnds(track.Points);
        }
        else
        {
            var pass0Info = CurveProcessing.CurvePass(track.Points, pass0OffsetM, closed: false, uTurnRadius);
            pass0Pts = CurveProcessing.ExtendPass(pass0Info);
        }
        var preview = GuidanceLinePreview.FromCurve(pass0Pts, isClosed: false);
        var rawPreview = GuidanceLinePreview.FromCurve(track.Points, isClosed: false);

        TestContext.Out.WriteLine($"[CFG] {label}: distAway={pass0OffsetM:F3}m uTurnR={uTurnRadius:F2}m");
        InspectOffsetPassGeometry(pass0Pts, preview);

        // Start on-line at station 20 m along the extended pass0 curve
        var rawStart = rawPreview.SampleAtTravelStation(20.0);
        var pass0StartProj = preview.Project(rawStart.Easting, rawStart.Northing, hintSegmentIndex: -1);
        double startPass0Station = pass0StartProj.StationM;
        var startSample = preview.SampleAtTravelStation(startPass0Station);

        var startWgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(startSample.Northing, startSample.Easting));
        rig.Simulator.Initialize(startWgs);
        rig.Simulator.SetHeading(startSample.HeadingRad);
        rig.Simulator.StepDistance = speedMs * GpsSimulationService.StepSeconds;

        rig.Pipeline.SetActiveTrack(track, 0, nudgeOffsetM);

        double simTimeSec = 0.0;
        long baseEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        double steerCmdDeg = 0.0;
        double lastWheelDeg = 0.0;

        void FeedTick(double dtSec)
        {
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

        // Prime 10 ticks so estimator & implement GPS initialize cleanly
        for (int i = 0; i < 10; i++)
        {
            FeedTick(SimDtSec);
        }

        rig.Pipeline.SetAutoSteerEngaged(true);

        var stations = new List<double>();
        var wpXtes = new List<double>();
        var tractorXtes = new List<double>();
        var cmdDegs = new List<double>();
        var wheelDegs = new List<double>();
        var etas = new List<double>();
        var solveMsList = new List<double>();

        double maxArtDeg = 0.0;
        double minEta = 10.0;
        double finalEta = 1.0;
        double totalDist = 0.0;
        double? prevE = null, prevN = null;
        int segHintW = -1, segHintT = -1, segHintRaw = -1;
        int steps = 0;

        // End slightly before raw curve end so we don't measure off-track exit
        double maxCurveStation = rawPreview.TotalLengthM - 30.0;
        double maxRunDistM = maxCurveStation - 20.0 + 40.0;
        int maxSteps = (int)Math.Ceiling(maxRunDistM / (speedMs * SimDtSec)) + 100;

        for (int i = 0; i < maxSteps; i++)
        {
            FeedTick(SimDtSec);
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

            var trProj = preview.Project(trE, trN, segHintT, localWindowSegments: 25);
            segHintT = trProj.SegmentIndex;
            double trXteSigned = trProj.SignedCrossTrackM;
            double trXte = Math.Abs(trXteSigned);

            var rawProj = rawPreview.Project(trE, trN, segHintRaw, localWindowSegments: 25);
            segHintRaw = rawProj.SegmentIndex;
            double curveS = rawProj.StationM;

            double wpXteSigned = trXteSigned;
            if (isRealistic && rig.Simulator.Realistic?.Rig is { } dynRig && rig.Simulator.Realistic.Plane is { } realPlane)
            {
                var wp = dynRig.WorkingPoint;
                var wpWgs = realPlane.ConvertGeoCoordToWgs84(new GeoCoord(wp.N, wp.E));
                var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
                var wpProj = preview.Project(wpLocal.Easting, wpLocal.Northing, segHintW, localWindowSegments: 25);
                segHintW = wpProj.SegmentIndex;
                wpXteSigned = wpProj.SignedCrossTrackM;
            }
            else if (rig.Simulator.ImplementGps is { } simImpl && simImpl.Plane is { } implPlane && double.IsFinite(simImpl.Working.E))
            {
                var wpWgs = implPlane.ConvertGeoCoordToWgs84(new GeoCoord(simImpl.Working.N, simImpl.Working.E));
                var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
                var wpProj = preview.Project(wpLocal.Easting, wpLocal.Northing, segHintW, localWindowSegments: 25);
                segHintW = wpProj.SegmentIndex;
                wpXteSigned = wpProj.SignedCrossTrackM;
            }
            else if (rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } snap)
            {
                var wpProj = preview.Project(snap.WorkingPointE, snap.WorkingPointN, segHintW, localWindowSegments: 25);
                segHintW = wpProj.SegmentIndex;
                wpXteSigned = wpProj.SignedCrossTrackM;
            }

            double wpXte = Math.Abs(wpXteSigned);
            double curEta = 1.0;
            if (rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } es)
            {
                double art = Math.Abs(es.HitchJointAngleDeg);
                if (art > maxArtDeg) maxArtDeg = art;
                curEta = es.SteeringEfficiencyEta;
                if (curEta < minEta) minEta = curEta;
                finalEta = curEta;
            }

            var mpcRes = rig.PassiveSteer.LastMpcResult;
            if (mpcRes.IsValid)
            {
                solveMsList.Add(mpcRes.SolveTimeMs);
            }

            stations.Add(curveS);
            wpXtes.Add(wpXte);
            tractorXtes.Add(trXte);
            cmdDegs.Add(steerCmdDeg);
            wheelDegs.Add(lastWheelDeg);
            etas.Add(curEta);

            if (curveS >= maxCurveStation || rig.DisengageCount > 0)
            {
                if (rig.DisengageCount > 0 && rig.PassiveSteer.CurrentEstimatorSnapshot is { } dSnap)
                {
                    TestContext.Out.WriteLine(
                        $"    [DIS] step={i} s={curveS:F1}m d={totalDist:F1}m tongueRes={dSnap.TongueLengthResidualM:F3}m art={dSnap.HitchJointAngleDeg:F1}deg eta={dSnap.SteeringEfficiencyEta:F2} reason={rig.LastDisengageReason}");
                }
                break;
            }
        }

        // Steady-state: after s >= 50 m through maxCurveStation
        var sWp = new List<double>();
        var sTr = new List<double>();
        var sSt = new List<double>();
        for (int i = 0; i < wpXtes.Count; i++)
        {
            if (stations[i] >= 50.0 && stations[i] <= maxCurveStation)
            {
                sWp.Add(wpXtes[i]);
                sTr.Add(tractorXtes[i]);
                sSt.Add(stations[i]);
            }
        }
        if (sWp.Count == 0)
        {
            sWp.AddRange(wpXtes);
            sTr.AddRange(tractorXtes);
            sSt.AddRange(stations);
        }

        var sortedWp = sWp.OrderBy(x => x).ToList();
        static double Pct(List<double> sorted, double q)
        {
            int idx = Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1);
            return sorted[idx];
        }
        static double Rms(List<double> xs) => Math.Sqrt(xs.Sum(x => x * x) / Math.Max(1, xs.Count));

        double within2In = 100.0 * sWp.Count(x => x <= 2.0 * MetersPerInch) / Math.Max(1, sWp.Count);
        double maxWp = 0.0;
        double maxWpS = 0.0;
        for (int i = 0; i < sWp.Count; i++)
        {
            if (sWp[i] > maxWp)
            {
                maxWp = sWp[i];
                maxWpS = sSt[i];
            }
        }

        var bends = new List<BendStats>(BendWindows.Length);
        foreach (var (name, startS, endS) in BendWindows)
        {
            double pkWp = 0.0, pkS = 0.0, pkCmd = 0.0, pkWhl = 0.0, mnEta = 10.0;
            int cnt = 0;
            for (int i = 0; i < wpXtes.Count; i++)
            {
                if (stations[i] >= startS && stations[i] <= endS)
                {
                    cnt++;
                    if (wpXtes[i] > pkWp) { pkWp = wpXtes[i]; pkS = stations[i]; }
                    if (Math.Abs(cmdDegs[i]) > pkCmd) pkCmd = Math.Abs(cmdDegs[i]);
                    if (Math.Abs(wheelDegs[i]) > pkWhl) pkWhl = Math.Abs(wheelDegs[i]);
                    if (etas[i] < mnEta) mnEta = etas[i];
                }
            }
            bends.Add(new BendStats(name, startS, endS, pkWp, pkS, pkCmd, pkWhl, mnEta > 5.0 ? 1.0 : mnEta, cnt));
        }

        var metrics = new RunMetrics(
            Label: label,
            PctWithin2In: within2In,
            SteadyRmsWpXteM: Rms(sWp),
            SteadyP50WpXteM: Pct(sortedWp, 0.50),
            SteadyP90WpXteM: Pct(sortedWp, 0.90),
            SteadyP95WpXteM: Pct(sortedWp, 0.95),
            SteadyMaxWpXteM: maxWp,
            SteadyMaxStationM: maxWpS,
            SteadyRmsTractorXteM: Rms(sTr),
            SteadyMaxTractorXteM: sTr.Max(),
            MaxCmdDeg: cmdDegs.Count > 0 ? cmdDegs.Max(Math.Abs) : 0.0,
            MaxWheelDeg: wheelDegs.Count > 0 ? wheelDegs.Max(Math.Abs) : 0.0,
            MaxArticulationDeg: maxArtDeg,
            MinEta: minEta > 5.0 ? 1.0 : minEta,
            FinalEta: finalEta,
            MeanSolveMs: solveMsList.Count > 0 ? solveMsList.Average() : 0.0,
            MaxSolveMs: solveMsList.Count > 0 ? solveMsList.Max() : 0.0,
            DisengageCount: rig.DisengageCount,
            LastDisengageReason: rig.LastDisengageReason,
            TotalDistanceM: totalDist,
            StepCount: steps,
            Bends: bends);

        TestContext.Out.WriteLine(
            $"[SIM] {metrics.Label,-32} | <=2in={metrics.PctWithin2In,5:F1}% | wpRMS={metrics.SteadyRmsWpXteM / MetersPerInch,4:F2}in ({metrics.SteadyRmsWpXteM,5:F3}m) p50={metrics.SteadyP50WpXteM / MetersPerInch,4:F2}in p90={metrics.SteadyP90WpXteM / MetersPerInch,4:F2}in p95={metrics.SteadyP95WpXteM / MetersPerInch,4:F2}in max={metrics.SteadyMaxWpXteM / MetersPerInch,5:F2}in ({metrics.SteadyMaxWpXteM,5:F3}m) @{metrics.SteadyMaxStationM:F0}m | trRMS={metrics.SteadyRmsTractorXteM / MetersPerInch,4:F2}in max={metrics.SteadyMaxTractorXteM / MetersPerInch,5:F2}in | cmd={metrics.MaxCmdDeg,4:F1} whl={metrics.MaxWheelDeg,4:F1} art={metrics.MaxArticulationDeg,4:F1} | eta={metrics.MinEta:F2}->{metrics.FinalEta:F2} | solve={metrics.MeanSolveMs:F2}/{metrics.MaxSolveMs:F2}ms | dis={metrics.DisengageCount}");

        foreach (var b in metrics.Bends)
        {
            if (b.Samples == 0) continue;
            TestContext.Out.WriteLine(
                $"      {b.Name} [{b.StartS,4:F0}..{b.EndS,4:F0}m]: peak={b.PeakWpXteM / MetersPerInch,5:F2}in ({b.PeakWpXteM,5:F3}m) @{b.PeakStationM,6:F1}m | cmd={b.PeakCmdDeg,4:F1}deg whl={b.PeakWheelDeg,4:F1}deg minEta={b.MinEta:F2}");
        }

        return metrics;
    }

    [Test]
    public void Cu166South_BuiltInSim_HoldsLineWithinTargets()
    {
        var results = new List<(RunMetrics Metrics, double MinPctWithin2In)>
        {
            (RunScenario("ExactLine Flat 6mph ws=25",  false, 25.0, Speed6MphMs, driveExactCenterline: true),  90.0),
            (RunScenario("ExactLine Real 6mph ws=25",  true,  25.0, Speed6MphMs, driveExactCenterline: true),  90.0),
            (RunScenario("Pass0 Flat 6mph ws=25",      false, 25.0, Speed6MphMs, driveExactCenterline: false), 90.0),
            (RunScenario("Pass0 Real 6mph ws=25",      true,  25.0, Speed6MphMs, driveExactCenterline: false), 90.0),
            (RunScenario("Pass0 Real 6mph ws=0(15)",   true,  0.0,  Speed6MphMs, driveExactCenterline: false), 90.0),
            (RunScenario("Pass0 Real 8mph ws=25",      true,  25.0, Speed8MphMs, driveExactCenterline: false), 85.0),
        };

        const double maxAllowedXteM = 6.0 * MetersPerInch;
        foreach (var (m, minPct) in results)
        {
            Assert.That(m.DisengageCount, Is.EqualTo(0), $"{m.Label} disengaged: {m.LastDisengageReason}");
            Assert.That(m.PctWithin2In, Is.GreaterThanOrEqualTo(minPct),
                $"{m.Label} spent only {m.PctWithin2In:F1}% within 2 in (target >= {minPct:F1}%)");
            Assert.That(m.SteadyMaxWpXteM, Is.LessThanOrEqualTo(maxAllowedXteM),
                $"{m.Label} max XTE {m.SteadyMaxWpXteM / MetersPerInch:F2} in at s={m.SteadyMaxStationM:F0} m exceeded 6.0 in");
        }
    }
}
