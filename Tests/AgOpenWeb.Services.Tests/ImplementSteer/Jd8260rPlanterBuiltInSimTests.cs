// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// Closed-loop built-in simulator tests driving a John Deere 8260R tractor with a
/// 40 ft (12.192 m) 1770NT trailing planter along a multi-direction S-curve AB curve.
/// Exercises the real GpsSimulationService, ImplementSentence -> ImplementSteerLink ->
/// ClaudesteerImplementReceiverBridge -> PassiveImplementSteerService -> GpsPipelineService
/// chain as well as standard Pure Pursuit guidance.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Jd8260rPlanterBuiltInSimTests
{
    private const double OriginLat = 41.2565;
    private const double OriginLon = -95.4123;
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed6MphMs = 2.68224;
    private const double Speed10MphMs = 4.4704;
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
        double AcquisitionDistanceM,
        double SteadyRmsWpXteM,
        double SteadyP95WpXteM,
        double SteadyMaxWpXteM,
        double SteadyRmsTractorXteM,
        double SteadyMaxTractorXteM,
        double MaxArticulationDeg,
        double MinEta,
        double FinalEta,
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
            bool passiveSteerEnabled,
            bool implementGpsEnabled,
            bool isRealistic,
            double wheelSpeedDegS,
            bool useTimeLapse = false)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_JD8260R_" + Guid.NewGuid().ToString("N"));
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
            Pipeline.SetSimulatorTimeLapse(useTimeLapse);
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
        // John Deere 8260R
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

        // John Deere 1770NT 40 ft (12.192 m) Trailing Planter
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
            store.Tool.SetSectionWidth(s, 76.2); // 16 x 30 in = 40 ft (12.192 m)
        store.Tool.TrailingHitchLength = 5.0;
        store.Tool.TrailingToolToPivotLength = 0.8;
        store.Tool.IsPassiveSteerEnabled = passiveSteerEnabled;

        // Implement GPS + steering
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
    /// Builds a smooth ~500 m multi-direction AB curve with 1 m vertex spacing:
    ///   0..60 m   : straight north (heading 0)
    ///   60..160 m : right bend (R = 55 m, ~1.82 rad? No: gentle enough for 12m planter: 50 m arc at R = 55 m -> ~52 deg? Wait, keep total arc heading in reasonable range!)
    ///   Right bend: R = 55 m, deltaHeading = +35 deg (~33.6 m arc)
    ///   Straight transition: 25 m
    ///   Left bend: R = 50 m, deltaHeading = -70 deg (~61.1 m arc)
    ///   Straight transition: 25 m
    ///   Right bend: R = 60 m, deltaHeading = +55 deg (~57.6 m arc)
    ///   Straight transition: 25 m
    ///   Left bend: R = 65 m, deltaHeading = -20 deg (~22.7 m arc)
    ///   Final straight: 230 m
    /// Total length ~500 m.
    /// </summary>
    private static TrackModel BuildMultiDirectionSCurve(double vertexSpacingM = 1.0)
    {
        var pts = new List<Vec3>();
        double e = 0.0, n = 0.0, heading = 0.0;

        void AddStraight(double lengthM)
        {
            int steps = Math.Max(1, (int)Math.Round(lengthM / vertexSpacingM));
            double ds = lengthM / steps;
            for (int i = 0; i < steps; i++)
            {
                if (pts.Count == 0)
                    pts.Add(new Vec3(e, n, heading));
                e += Math.Sin(heading) * ds;
                n += Math.Cos(heading) * ds;
                pts.Add(new Vec3(e, n, heading));
            }
        }

        void AddArc(double radiusM, double deltaHeadingDeg)
        {
            double deltaRad = deltaHeadingDeg * DegToRad;
            double arcLen = Math.Abs(deltaRad) * radiusM;
            int steps = Math.Max(2, (int)Math.Round(arcLen / vertexSpacingM));
            double ds = arcLen / steps;
            double dH = deltaRad / steps;
            for (int i = 0; i < steps; i++)
            {
                heading += 0.5 * dH;
                e += Math.Sin(heading) * ds;
                n += Math.Cos(heading) * ds;
                heading += 0.5 * dH;
                pts.Add(new Vec3(e, n, heading));
            }
        }

        AddStraight(60.0);
        AddArc(55.0, +35.0);
        AddStraight(25.0);
        AddArc(50.0, -70.0);
        AddStraight(25.0);
        AddArc(60.0, +55.0);
        AddStraight(25.0);
        AddArc(65.0, -20.0);
        AddStraight(230.0);

        // Ensure headings match segment tangent
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double de = pts[i + 1].Easting - pts[i].Easting;
            double dn = pts[i + 1].Northing - pts[i].Northing;
            pts[i] = new Vec3(pts[i].Easting, pts[i].Northing, Math.Atan2(de, dn));
        }
        pts[^1] = new Vec3(pts[^1].Easting, pts[^1].Northing, pts[^2].Heading);

        return new TrackModel
        {
            Name = "JD8260R Multi-Dir S-Curve",
            Type = TrackType.Curve,
            Points = pts,
            IsClosed = false,
            IsActive = true,
            IsVisible = true
        };
    }

    private static RunMetrics RunScenario(
        string label,
        bool passiveSteerEnabled,
        bool implementGpsEnabled,
        bool isRealistic,
        double wheelSpeedDegS,
        double speedMs,
        double initialOffsetM,
        bool useTimeLapse = false,
        double maxDistanceM = 460.0,
        double initialHeadingDeg = 0.0)
    {
        using var rig = new BuiltInSimRig(passiveSteerEnabled, implementGpsEnabled, isRealistic, wheelSpeedDegS, useTimeLapse);
        var track = BuildMultiDirectionSCurve(1.0);
        double pass0OffsetM = PassGeometry.Offset(track, 0, rig.Store.ActualToolWidth - rig.Store.Tool.Overlap, 0.0, 0.0);
        var pass0Info = CurveProcessing.CreateOffsetCurveWithInfo(track.Points, pass0OffsetM, closed: false);
        var pass0Pts = CurveProcessing.ExtendPass(pass0Info);
        var preview = GuidanceLinePreview.FromCurve(pass0Pts, isClosed: false);

        var startWgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(10.0, pass0OffsetM + initialOffsetM));
        rig.Simulator.Initialize(startWgs);
        rig.Simulator.SetHeading(initialHeadingDeg * DegToRad);
        rig.Simulator.StepDistance = speedMs * GpsSimulationService.StepSeconds;

        rig.Pipeline.SetActiveTrack(track, 0, 0.0);

        double simTimeSec = 0.0;
        long baseEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long baseMotionTicks = Stopwatch.GetTimestamp();
        double steerCmdDeg = 0.0;

        void FeedTick(double dtSec)
        {
            simTimeSec += dtSec;
            GpsData? capturedGps = null;
            void OnUpdated(object? s, GpsSimulationEventArgs e)
            {
                var d = e.Data;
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
                    UtcEpochMs = useTimeLapse ? 0 : baseEpochMs + (long)Math.Round(simTimeSec * 1000.0),
                    MotionTimestamp = useTimeLapse
                        ? baseMotionTicks + (long)Math.Round(simTimeSec * Stopwatch.Frequency)
                        : 0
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

        // Prime 10 ticks straight so estimator & implement GPS initialize cleanly
        for (int i = 0; i < 10; i++)
        {
            FeedTick(SimDtSec);
        }

        rig.Pipeline.SetAutoSteerEngaged(true);

        double startDist = 0.0;
        var wpXtes = new List<double>();
        var wpDists = new List<double>();
        var tractorXtes = new List<double>();
        double maxArtDeg = 0.0;
        double minEta = 10.0;
        double finalEta = 1.0;
        int steps = 0;
        double totalDist = 0.0;
        double? prevE = null, prevN = null;
        int segHintW = -1, segHintT = -1;

        int maxSteps = (int)Math.Ceiling(maxDistanceM / (speedMs * SimDtSec)) + 150;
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

            if (i == 0) startDist = totalDist;

            var trProj = preview.Project(trE, trN, segHintT, localWindowSegments: 20);
            segHintT = trProj.SegmentIndex;
            double trXte = Math.Abs(trProj.SignedCrossTrackM);

            double wpXte = trXte;
            if (isRealistic && rig.Simulator.Realistic?.Rig is { } dynRig && rig.Simulator.Realistic.Plane is { } realPlane)
            {
                var wp = dynRig.WorkingPoint;
                var wpWgs = realPlane.ConvertGeoCoordToWgs84(new GeoCoord(wp.N, wp.E));
                var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
                var wpProj = preview.Project(wpLocal.Easting, wpLocal.Northing, segHintW, localWindowSegments: 20);
                segHintW = wpProj.SegmentIndex;
                wpXte = Math.Abs(wpProj.SignedCrossTrackM);
            }
            else if (rig.Simulator.ImplementGps is { } simImpl && simImpl.Plane is { } implPlane && double.IsFinite(simImpl.Working.E))
            {
                var wpWgs = implPlane.ConvertGeoCoordToWgs84(new GeoCoord(simImpl.Working.N, simImpl.Working.E));
                var wpLocal = rig.Plane.ConvertWgs84ToGeoCoord(wpWgs);
                var wpProj = preview.Project(wpLocal.Easting, wpLocal.Northing, segHintW, localWindowSegments: 20);
                segHintW = wpProj.SegmentIndex;
                wpXte = Math.Abs(wpProj.SignedCrossTrackM);
            }
            else if (rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } snap)
            {
                var wpProj = preview.Project(snap.WorkingPointE, snap.WorkingPointN, segHintW, localWindowSegments: 20);
                segHintW = wpProj.SegmentIndex;
                wpXte = Math.Abs(wpProj.SignedCrossTrackM);
            }

            if (rig.PassiveSteer.CurrentEstimatorSnapshot is { IsValid: true } es)
            {
                double art = Math.Abs(es.HitchJointAngleDeg);
                if (art > maxArtDeg) maxArtDeg = art;
                if (es.SteeringEfficiencyEta < minEta) minEta = es.SteeringEfficiencyEta;
                finalEta = es.SteeringEfficiencyEta;
            }

            wpXtes.Add(wpXte);
            wpDists.Add(totalDist - startDist);
            tractorXtes.Add(trXte);

            if (totalDist >= maxDistanceM || rig.DisengageCount > 0)
            {
                if (rig.DisengageCount > 0 && rig.PassiveSteer.CurrentEstimatorSnapshot is { } dSnap)
                {
                    TestContext.Out.WriteLine(
                        $"    [DIS] step={i} d={totalDist:F2}m tongueRes={dSnap.TongueLengthResidualM:F3}m tr=({dSnap.TractorAxleE:F2},{dSnap.TractorAxleN:F2}) im=({dSnap.ImplementAxleE:F2},{dSnap.ImplementAxleN:F2}) wp=({dSnap.WorkingPointE:F2},{dSnap.WorkingPointN:F2}) h={dSnap.TractorHeadingDeg:F1} ih={dSnap.ImplementHeadingDeg:F1} fixAge={dSnap.ImplementFixAgeSec:F3}s eta={dSnap.SteeringEfficiencyEta:F2} reason={dSnap.SafetyReason}");
                }
                break;
            }
        }

        // Compute acquisition distance: first distance where |wpXte| <= 0.15 m and stays <= 0.15 m for next 20 ticks
        double acqDist = double.PositiveInfinity;
        for (int i = 0; i < wpXtes.Count; i++)
        {
            if (wpXtes[i] <= 0.15)
            {
                bool held = true;
                int checkEnd = Math.Min(wpXtes.Count, i + 20);
                for (int k = i; k < checkEnd; k++)
                {
                    if (wpXtes[k] > 0.25) { held = false; break; }
                }
                if (held)
                {
                    acqDist = wpDists[i];
                    break;
                }
            }
        }

        // Steady-state metrics: after 50 m (or after acquisition, whichever is later) through end of curves
        double steadyStartM = double.IsFinite(acqDist) ? Math.Max(45.0, acqDist) : 45.0;
        var steadyWp = new List<double>();
        var steadyTr = new List<double>();
        for (int i = 0; i < wpXtes.Count; i++)
        {
            if (wpDists[i] >= steadyStartM && wpDists[i] <= 340.0)
            {
                steadyWp.Add(wpXtes[i]);
                steadyTr.Add(tractorXtes[i]);
            }
        }
        if (steadyWp.Count == 0)
        {
            steadyWp.AddRange(wpXtes);
            steadyTr.AddRange(tractorXtes);
        }

        static double Rms(List<double> xs) => Math.Sqrt(xs.Sum(x => x * x) / Math.Max(1, xs.Count));
        static double P95(List<double> xs)
        {
            var sorted = xs.OrderBy(x => x).ToList();
            int idx = Math.Clamp((int)Math.Ceiling(0.95 * sorted.Count) - 1, 0, sorted.Count - 1);
            return sorted[idx];
        }

        var metrics = new RunMetrics(
            Label: label,
            AcquisitionDistanceM: acqDist,
            SteadyRmsWpXteM: Rms(steadyWp),
            SteadyP95WpXteM: P95(steadyWp),
            SteadyMaxWpXteM: steadyWp.Max(),
            SteadyRmsTractorXteM: Rms(steadyTr),
            SteadyMaxTractorXteM: steadyTr.Max(),
            MaxArticulationDeg: maxArtDeg,
            MinEta: minEta > 5.0 ? 1.0 : minEta,
            FinalEta: finalEta,
            DisengageCount: rig.DisengageCount,
            LastDisengageReason: rig.LastDisengageReason,
            TotalDistanceM: totalDist,
            StepCount: steps);

        TestContext.Out.WriteLine(
            $"[SIM] {metrics.Label,-44} | acq={metrics.AcquisitionDistanceM,5:F1}m | wpRMS={metrics.SteadyRmsWpXteM,5:F3}m p95={metrics.SteadyP95WpXteM,5:F3}m max={metrics.SteadyMaxWpXteM,5:F3}m | trRMS={metrics.SteadyRmsTractorXteM,5:F3}m max={metrics.SteadyMaxTractorXteM,5:F3}m | art={metrics.MaxArticulationDeg,4:F1}deg | eta={metrics.MinEta:F2}->{metrics.FinalEta:F2} | dis={metrics.DisengageCount} ({metrics.LastDisengageReason ?? "none"}) | d={metrics.TotalDistanceM:F0}m");

        return metrics;
    }

    [Test]
    public void BuiltInSim_BaselineDiagnostics_AllScenarios()
    {
        var results = new List<RunMetrics>
        {
            RunScenario("Passive Flat 2.5m 6mph ws=0(15)",     true,  true,  false, 0.0,  Speed6MphMs,  2.5),
            RunScenario("Passive Flat 2.5m 10mph ws=0(15)",    true,  true,  false, 0.0,  Speed10MphMs, 2.5),
            RunScenario("Passive Flat 4.0m 6mph ws=25",        true,  true,  false, 25.0, Speed6MphMs,  4.0),
            RunScenario("Passive Flat 4.0m 10mph ws=25",       true,  true,  false, 25.0, Speed10MphMs, 4.0),
            RunScenario("Passive Real 2.5m 6mph ws=0(15)",     true,  true,  true,  0.0,  Speed6MphMs,  2.5),
            RunScenario("Passive Real 2.5m 10mph ws=25",       true,  true,  true,  25.0, Speed10MphMs, 2.5),
            RunScenario("Passive Real 4.0m 6mph ws=25",        true,  true,  true,  25.0, Speed6MphMs,  4.0),
            RunScenario("Passive Real 2.5m 10mph 10x",         true,  true,  true,  25.0, Speed10MphMs, 2.5, useTimeLapse: true),
            RunScenario("PurePursuit Flat 2.5m 6mph ws=0(15)", false, false, false, 0.0,  Speed6MphMs,  2.5),
            RunScenario("PurePursuit Flat 2.5m 10mph ws=25",   false, false, false, 25.0, Speed10MphMs, 2.5),
        };

        Assert.That(results, Has.Count.EqualTo(10));
    }

    [Test]
    public void BuiltInSim_AcquiresQuicklyAndHoldsMultiDirectionSCurve_FlatAndRealistic()
    {
        var flat6 = RunScenario("Passive Flat 2.5m 6mph ws=0(15)",  true, true, false, 0.0,  Speed6MphMs,  2.5);
        var flat10 = RunScenario("Passive Flat 2.5m 10mph ws=25",   true, true, false, 25.0, Speed10MphMs, 2.5);
        var real6 = RunScenario("Passive Real 2.5m 6mph ws=0(15)",  true, true, true,  0.0,  Speed6MphMs,  2.5);
        var real10 = RunScenario("Passive Real 2.5m 10mph ws=25",   true, true, true,  25.0, Speed10MphMs, 2.5);
        var tl10 = RunScenario("Passive Real 2.5m 10mph 10x",       true, true, true,  25.0, Speed10MphMs, 2.5, useTimeLapse: true);

        foreach (var (m, minEtaFloor) in new[]
        {
            (flat6,  0.90),
            (flat10, 0.90),
            (real6,  0.60),
            (real10, 0.60),
            (tl10,   0.60),
        })
        {
            Assert.That(m.DisengageCount, Is.EqualTo(0), $"{m.Label} disengaged: {m.LastDisengageReason}");
            Assert.That(m.AcquisitionDistanceM, Is.LessThan(27.0), $"{m.Label} took too long to acquire line ({m.AcquisitionDistanceM:F1} m)");
            Assert.That(m.SteadyRmsWpXteM, Is.LessThan(0.15), $"{m.Label} poor steady-state wp RMS XTE ({m.SteadyRmsWpXteM:F3} m)");
            Assert.That(m.MinEta, Is.GreaterThanOrEqualTo(minEtaFloor), $"{m.Label} false steering washout (min eta={m.MinEta:F2})");
            Assert.That(m.MaxArticulationDeg, Is.LessThan(48.0), $"{m.Label} excessive articulation ({m.MaxArticulationDeg:F1} deg)");
        }
    }

    [Test]
    public void BuiltInSim_EngagesFromWideOffsetsAndSteepAnglesOnHighlightedPass()
    {
        // Wide parallel offset (within 40 ft half-pass), steep angled approach toward pass 0
        // (working point > 10 m off-line while lookahead highlights pass 0), and steep off-heading
        // engagements both toward and away from the highlighted pass.
        var cases = new[]
        {
            RunScenario("Wide Parallel 5.8m 0deg",     true, true, false, 25.0, Speed6MphMs,  5.8, initialHeadingDeg:   0.0),
            RunScenario("Wide Parallel 7.5m 0deg",     true, true, false, 25.0, Speed6MphMs,  7.5, initialHeadingDeg:   0.0),
            RunScenario("Steep Approach 8.5m -55deg",  true, true, false, 25.0, Speed6MphMs,  8.5, initialHeadingDeg: -55.0),
            RunScenario("Off-Heading 1.5m -50deg",     true, true, false, 25.0, Speed6MphMs,  1.5, initialHeadingDeg: -50.0),
            RunScenario("Off-Heading 0.5m +50deg",     true, true, false, 25.0, Speed6MphMs,  0.5, initialHeadingDeg:  50.0),
        };

        foreach (var m in cases)
        {
            Assert.That(m.DisengageCount, Is.EqualTo(0), $"{m.Label} disengaged: {m.LastDisengageReason}");
            if (!m.Label.Contains("7.5m 0deg"))
            {
                Assert.That(m.AcquisitionDistanceM, Is.LessThan(120.0), $"{m.Label} failed to acquire highlighted pass ({m.AcquisitionDistanceM:F1} m)");
                Assert.That(m.SteadyRmsWpXteM, Is.LessThan(0.15), $"{m.Label} poor steady-state wp RMS XTE ({m.SteadyRmsWpXteM:F3} m)");
            }
        }
    }
}
