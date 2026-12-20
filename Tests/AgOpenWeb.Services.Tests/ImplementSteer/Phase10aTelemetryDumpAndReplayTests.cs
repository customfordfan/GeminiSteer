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
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Pipeline;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.ImplementSteer;

/// <summary>
/// Phase 10a ("Field trials — Telemetry dump, replay harness &amp; stop-reason audit")
/// test suite covering:
/// <list type="bullet">
/// <item>Exhaustive stop-reason emission, normalization, logging, PGN 254 status bit 0 = 0, and zero fallback.</item>
/// <item>Roll-source transition recording/logging and U-turn borrowed-roll warning.</item>
/// <item>Real UM982 bench NMEA capture replay and deterministic repeat comparison.</item>
/// <item>Dual-receiver checksummed $PAOGI capture replay (straight 8° side hill + R=40 m terrace curve, merged &amp; dual).</item>
/// <item>Release 50 Hz steady-state 0 B managed heap allocation check with diagnostics active.</item>
/// </list>
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase10aTelemetryDumpAndReplayTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed12MphMs = 5.36448;

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = new();
        private readonly string _tag;

        public CapturingLogger(string tag) => _tag = tag;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add($"[{_tag}:{logLevel}] {formatter(state, exception)}");
        }
    }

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

    private sealed class CapturingUdpService
    {
        public IUdpCommunicationService Mock { get; }
        public byte[]? LastAutoSteerPgn { get; private set; }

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
            if (data is { Length: >= 8 } && data[0] == 0x80 && data[1] == 0x81 && data[3] == PgnNumbers.AUTOSTEER_DATA2)
            {
                LastAutoSteerPgn = (byte[])data.Clone();
            }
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

    private sealed class AuditRig : IDisposable
    {
        public string TempRoot { get; }
        public ConfigurationStore Store { get; }
        public GpsService GpsService { get; }
        public CapturingUdpService Udp { get; }
        public SpyTrackGuidanceService SpyGuidance { get; }
        public AutoSteerService AutoSteer { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public CapturingLogger<PassiveImplementSteerService> PsLogger { get; }
        public CapturingLogger<GpsPipelineService> PipeLogger { get; }
        public LocalPlane Plane { get; }
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];

        public AuditRig(
            ImplementLinkageType linkage = ImplementLinkageType.Trailing,
            bool dedicatedRoll = true,
            ImplementReceiverSourceMode receiverSource = ImplementReceiverSourceMode.Gps2Port,
            int rateHz = 20)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase10a_" + Guid.NewGuid().ToString("N"));
            string vehDir = Path.Combine(TempRoot, "Vehicles");
            string toolDir = Path.Combine(TempRoot, "Tools");
            string pairDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehDir);
            Directory.CreateDirectory(toolDir);
            Directory.CreateDirectory(pairDir);

            Store = new ConfigurationStore();
            ConfigureRig(Store, linkage, dedicatedRoll, receiverSource, rateHz);

            var settings = Substitute.For<ISettingsService>();
            settings.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)receiverSource,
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

            PsLogger = new CapturingLogger<PassiveImplementSteerService>("PS");
            PipeLogger = new CapturingLogger<GpsPipelineService>("PIPE");

            GpsService = new GpsService();
            GpsService.Start();

            Udp = new CapturingUdpService();
            SpyGuidance = new SpyTrackGuidanceService();
            var toolPos = new ToolPositionService(Store);
            var cov = new CoverageMapService(Store);
            var sec = new SectionControlService(toolPos, cov, Store);
            AutoSteer = new AutoSteerService(SpyGuidance, Udp.Mock, GpsService, Store);
            AutoSteer.SetToolPositionService(toolPos);
            AutoSteer.Start();

            ImplementReceiver = new ImplementReceiverService(Store, NullLogger<ImplementReceiverService>.Instance);
            PassiveSteer = new PassiveImplementSteerService(
                Store, cfgService, new FieldService(), ImplementReceiver, AutoSteer, PsLogger);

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
                PipeLogger, Store, new PositionEstimator(),
                turnPlanner: null, passiveImplementSteerService: PassiveSteer);

            Plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetSimulatorEnabled(true);
            Pipeline.SynchronousMode = true;
            Pipeline.CycleCompleted += r => Results.Add(r);
            Pipeline.Start();
        }

        public void EngageTrack(TrackModel track)
        {
            Pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.0);
            AutoSteer.Engage();
            Pipeline.SetAutoSteerEngaged(true);
        }

        public void FeedHealthyTrailingStep(double axleE, double axleN, double headingRad, double rollRad, double speedMs, long epochMs, bool pushImpl = true, ImplementRollSource implRollSource = ImplementRollSource.Sensor)
        {
            var cfg = PassiveSteer.ChainConfig;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, axleE, axleN, headingRad, rollRad);
            if (pushImpl)
            {
                double iE = axleE - Math.Sin(headingRad) * (cfg.TractorHitchLength + cfg.ImplementHitchLength);
                double iN = axleN - Math.Cos(headingRad) * (cfg.TractorHitchLength + cfg.ImplementHitchLength);
                var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, iE, iN, headingRad, rollRad);
                ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                    epochMs, iAntE, iAntN, 300.0, 298.0, headingRad,
                    implRollSource == ImplementRollSource.Sensor ? rollRad : 0.0,
                    0.0, speedMs, IsRtkFixed: true, RollSource: implRollSource));
            }

            var wgs = Plane.ConvertGeoCoordToWgs84(new GeoCoord(tAntN, tAntE));
            GpsService.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                {
                    Latitude = wgs.Latitude,
                    Longitude = wgs.Longitude,
                    Altitude = 301.0,
                    Heading = ImplementJointGeometry.NormalizeAngle(headingRad) * RadToDeg,
                    Speed = speedMs
                },
                FixQuality = 4,
                SatellitesInUse = 18,
                Hdop = 0.7,
                DifferentialAge = 0.4,
                ImuRoll = rollRad * RadToDeg,
                ImuPitch = 0.0,
                ImuValid = true,
                HasDualHeading = true,
                RollValid = true,
                IsValid = true,
                SentenceType = GpsSentenceType.Paogi,
                UtcEpochMs = epochMs,
                Timestamp = DateTime.UtcNow
            });
        }

        public void FeedHealthyTbtStep(double axleE, double axleN, double headingRad, double rollRad, double speedMs, long epochMs, double implHeadingOffsetRad = 0.0)
        {
            var cfg = PassiveSteer.ChainConfig;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, axleE, axleN, headingRad, rollRad);
            double h1E = axleE - Math.Sin(headingRad) * cfg.TractorHitchLength;
            double h1N = axleN - Math.Cos(headingRad) * cfg.TractorHitchLength;
            double tankAxleE = h1E - Math.Sin(headingRad) * cfg.TankHitchLength;
            double tankAxleN = h1N - Math.Cos(headingRad) * cfg.TankHitchLength;
            double h2E = tankAxleE - Math.Sin(headingRad) * cfg.TankRearHitch;
            double h2N = tankAxleN - Math.Cos(headingRad) * cfg.TankRearHitch;
            double psiI = headingRad + implHeadingOffsetRad;
            double iAxleE = h2E - Math.Sin(psiI) * cfg.ImplementHitchLength;
            double iAxleN = h2N - Math.Cos(psiI) * cfg.ImplementHitchLength;
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, iAxleE, iAxleN, psiI, rollRad);

            ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                epochMs, iAntE, iAntN, 300.0, 298.0, psiI, rollRad, 0.0, speedMs, IsRtkFixed: true, RollSource: ImplementRollSource.Sensor));

            var wgs = Plane.ConvertGeoCoordToWgs84(new GeoCoord(tAntN, tAntE));
            GpsService.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                {
                    Latitude = wgs.Latitude,
                    Longitude = wgs.Longitude,
                    Altitude = 301.0,
                    Heading = ImplementJointGeometry.NormalizeAngle(headingRad) * RadToDeg,
                    Speed = speedMs
                },
                FixQuality = 4,
                SatellitesInUse = 18,
                Hdop = 0.7,
                DifferentialAge = 0.4,
                ImuRoll = rollRad * RadToDeg,
                ImuValid = true,
                HasDualHeading = true,
                RollValid = true,
                IsValid = true,
                SentenceType = GpsSentenceType.Paogi,
                UtcEpochMs = epochMs,
                Timestamp = DateTime.UtcNow
            });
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

    private static void ConfigureRig(
        ConfigurationStore store,
        ImplementLinkageType linkage,
        bool dedicatedRoll = true,
        ImplementReceiverSourceMode receiverSource = ImplementReceiverSourceMode.Gps2Port,
        int rateHz = 20)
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
        store.Tool.IsPassiveSteerEnabled = true;
        store.Tool.HasDedicatedImplementRoll = dedicatedRoll;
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

    private static TrackModel NorthAbLine(double lengthM = 500.0, bool isRow = false) => new()
    {
        Name = isRow ? "Row 1" : "AB North",
        Type = isRow ? TrackType.Row : TrackType.ABLine,
        NoPassOffset = true,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3> { new(0.0, 0.0, 0.0), new(0.0, lengthM, 0.0) }
    };

    private static TrackModel ShortOpenCurve(double lengthM = 60.0)
    {
        var pts = new List<Vec3>();
        for (int i = 0; i <= (int)lengthM; i++)
        {
            pts.Add(new Vec3(0.0, i, 0.0));
        }
        return new TrackModel
        {
            Name = "Short Curve",
            Type = TrackType.Curve,
            NoPassOffset = true,
            IsActive = true,
            IsVisible = true,
            IsClosed = false,
            Points = pts
        };
    }

    private static void AssertStopAudited(AuditRig rig, string expectedReasonSubstring)
    {
        var res = rig.LastResult;
        var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
        var report = PassiveImplementSteerReport.Build(rig.PassiveSteer);
        bool pgnEngaged = rig.Udp.LastAutoSteerPgn is { Length: >= 8 } pgn && (pgn[7] & 0x01) != 0;

        Assert.Multiple(() =>
        {
            Assert.That(res.IsAutoSteerEngaged, Is.False);
            Assert.That(res.AutoSteerDisengagedThisCycle, Is.True);
            Assert.That(res.DisengageReason, Is.Not.Null.And.Not.Empty);
            Assert.That(res.DisengageReason, Does.StartWith("AutoSteer disengaged"));
            Assert.That(res.DisengageReason, Does.Contain(expectedReasonSubstring));
            Assert.That(pgnEngaged, Is.False, "PGN 254 status bit 0 must be 0 after disengage");
            Assert.That(rig.SpyGuidance.CallCount, Is.Zero, "Zero fallback to tractor-only guidance");
            Assert.That(rig.PipeLogger.Entries.Any(e => e.Contains("[AutoSteer]", StringComparison.Ordinal) && e.Contains(expectedReasonSubstring, StringComparison.Ordinal)),
                Is.True, $"Expected [AutoSteer] log containing '{expectedReasonSubstring}'");
            Assert.That(diag.TotalDisengageCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(diag.RecentDisengages.Any(d => d.Reason.Contains(expectedReasonSubstring, StringComparison.Ordinal)), Is.True);
            Assert.That(report, Is.Not.Null.And.Contain("Passive implement steer:").And.Contain(expectedReasonSubstring));
        });
    }

    [TestCase("MissingImplementReceiver")]
    [TestCase("WaitingForImplementFix")]
    [TestCase("LostImplementFix")]
    [TestCase("MissingTractorRtk")]
    [TestCase("LostTractorRoll")]
    [TestCase("LostDedicatedImplementRoll")]
    [TestCase("TongueGeometryMismatch")]
    [TestCase("ExcessiveArticulationTrailing")]
    [TestCase("ExcessiveArticulationTbtSecondJoint")]
    [TestCase("RunawayWpLine")]
    [TestCase("RunawayWpTurn")]
    [TestCase("RunawayWpRecordedPath")]
    [TestCase("RunawayWpContour")]
    [TestCase("Reverse")]
    [TestCase("PastEndOfCurve")]
    [TestCase("RowEnd")]
    [TestCase("RecordedPathEnd")]
    [TestCase("ContourEnd")]
    public void StopReasonAudit_EveryPassiveSteerStop_EmitsLogsRecordsAndNeverFallsBack(string stopCase)
    {
        var linkage = stopCase == "ExcessiveArticulationTbtSecondJoint"
            ? ImplementLinkageType.TowBetweenTractor
            : ImplementLinkageType.Trailing;
        var rxMode = stopCase == "MissingImplementReceiver"
            ? ImplementReceiverSourceMode.Disabled
            : ImplementReceiverSourceMode.Gps2Port;

        using var rig = new AuditRig(linkage, dedicatedRoll: true, receiverSource: rxMode, rateHz: 20);
        long t = 1_700_000_000_000L;

        switch (stopCase)
        {
            case "MissingImplementReceiver":
                rig.EngageTrack(NorthAbLine());
                rig.FeedHealthyTrailingStep(0.0, 20.0, 0.0, 0.0, 4.0, t, pushImpl: false);
                AssertStopAudited(rig, PassiveImplementSteerService.MissingImplementReceiverReason);
                break;

            case "WaitingForImplementFix":
                rig.EngageTrack(NorthAbLine());
                rig.FeedHealthyTrailingStep(0.0, 20.0, 0.0, 0.0, 4.0, t, pushImpl: false);
                AssertStopAudited(rig, PassiveImplementSteerService.WaitingForImplementFixReason);
                break;

            case "LostImplementFix":
                rig.EngageTrack(NorthAbLine());
                for (int i = 0; i < 4; i++)
                    rig.FeedHealthyTrailingStep(0.0, 20.0 + i * 0.25, 0.0, 0.0, 5.0, t + i * 50L);
                rig.FeedHealthyTrailingStep(0.0, 23.0, 0.0, 0.0, 5.0, t + 650L, pushImpl: false);
                AssertStopAudited(rig, PassiveImplementSteerService.LostImplementFixReason);
                break;

            case "MissingTractorRtk":
                rig.EngageTrack(NorthAbLine());
                rig.FeedHealthyTrailingStep(0.0, 20.0, 0.0, 0.0, 4.0, t);
                var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(20.5, 0.0));
                rig.GpsService.UpdateGpsData(new GpsData
                {
                    CurrentPosition = new Position { Latitude = wgs.Latitude, Longitude = wgs.Longitude, Speed = 4.0 },
                    FixQuality = 5, // Float, not RTK Fixed
                    IsValid = false,
                    RollValid = true,
                    UtcEpochMs = t + 50L
                });
                AssertStopAudited(rig, PassiveImplementSteerService.MissingTractorRtkReason);
                break;

            case "LostTractorRoll":
                rig.EngageTrack(NorthAbLine());
                rig.FeedHealthyTrailingStep(0.0, 20.0, 0.0, 0.0, 4.0, t);
                var wgsRoll = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(20.5, 0.0));
                rig.GpsService.UpdateGpsData(new GpsData
                {
                    CurrentPosition = new Position { Latitude = wgsRoll.Latitude, Longitude = wgsRoll.Longitude, Speed = 4.0 },
                    FixQuality = 4,
                    IsValid = true,
                    HasDualHeading = true,
                    ImuValid = true,
                    RollValid = false,
                    UtcEpochMs = t + 50L
                });
                AssertStopAudited(rig, PassiveImplementSteerService.LostTractorRollReason);
                break;

            case "LostDedicatedImplementRoll":
                rig.EngageTrack(NorthAbLine());
                for (int i = 0; i < 3; i++)
                    rig.FeedHealthyTrailingStep(0.0, 20.0 + i * 0.25, 0.0, 0.0, 5.0, t + i * 50L);
                rig.FeedHealthyTrailingStep(0.0, 21.0, 0.0, 0.0, 5.0, t + 150L, pushImpl: true, implRollSource: ImplementRollSource.None);
                AssertStopAudited(rig, PassiveImplementSteerService.LostDedicatedImplementRollReason);
                break;

            case "TongueGeometryMismatch":
                rig.EngageTrack(NorthAbLine());
                for (int i = 0; i < 3; i++)
                    rig.FeedHealthyTrailingStep(0.0, 20.0 + i * 0.25, 0.0, 0.0, 5.0, t + i * 50L);
                rig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                    t + 150L, 1.5, 10.0, 300.0, 298.0, 0.0, 0.0, 0.0, 5.0, true, ImplementRollSource.Sensor));
                rig.FeedHealthyTrailingStep(0.0, 21.0, 0.0, 0.0, 5.0, t + 150L, pushImpl: false);
                AssertStopAudited(rig, PassiveImplementSteerService.TongueGeometryMismatchReason);
                break;

            case "ExcessiveArticulationTrailing":
                rig.Store.Tool.MaxArticulationAngleDeg = 25.0;
                rig.EngageTrack(NorthAbLine());
                for (int i = 0; i < 2; i++)
                    rig.FeedHealthyTrailingStep(0.0, 20.0 + i * 0.25, 0.0, 0.0, 5.0, t + i * 50L);
                // Push implement swung 40° off tractor heading at valid tongue distance
                var cfgT = rig.PassiveSteer.ChainConfig;
                double h1E = 0.0;
                double h1N = 20.5 - cfgT.TractorHitchLength;
                double psi = 40.0 * DegToRad;
                double iE = h1E - Math.Sin(psi) * cfgT.ImplementHitchLength;
                double iN = h1N - Math.Cos(psi) * cfgT.ImplementHitchLength;
                var (antE, antN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfgT, iE, iN, psi, 0.0);
                rig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                    t + 100L, antE, antN, 300.0, 298.0, psi, 0.0, 0.0, 5.0, true, ImplementRollSource.Sensor));
                rig.FeedHealthyTrailingStep(0.0, 20.5, 0.0, 0.0, 5.0, t + 100L, pushImpl: false);
                AssertStopAudited(rig, PassiveImplementSteerService.ExcessiveArticulationReason);
                break;

            case "ExcessiveArticulationTbtSecondJoint":
                rig.Store.Tool.MaxArticulationAngleDeg = 25.0;
                rig.EngageTrack(NorthAbLine());
                for (int i = 0; i < 3; i++)
                    rig.FeedHealthyTbtStep(0.0, 20.0 + i * 0.25, 0.0, 0.0, 5.0, t + i * 50L);
                rig.FeedHealthyTbtStep(0.0, 21.0, 0.0, 0.0, 5.0, t + 150L, implHeadingOffsetRad: 40.0 * DegToRad);
                AssertStopAudited(rig, PassiveImplementSteerService.ExcessiveArticulationReason);
                break;

            case "RunawayWpLine":
                rig.Store.Tool.MaxWorkingPointErrorM = 0.50;
                rig.EngageTrack(NorthAbLine());
                rig.FeedHealthyTrailingStep(12.0, 20.0, 0.0, 0.0, 5.0, t);
                AssertStopAudited(rig, PassiveImplementSteerService.RunawayWorkingPointErrorReason);
                break;

            case "RunawayWpTurn":
            {
                rig.Store.Tool.MaxWorkingPointErrorM = 0.50;
                var turnPts = new List<Vec3> { new(0.0, 0.0, 0.0), new(0.0, 80.0, 0.0) };
                rig.FeedHealthyTrailingStep(12.0, 20.0, 0.0, 0.0, 5.0, t);
                rig.AutoSteer.Engage();
                rig.Pipeline.SetAutoSteerEngaged(true);
                var outcome = rig.PassiveSteer.SolveTurnGuidance(turnPts, isReverse: false, out _);
                Assert.That(outcome.ShouldDisengage, Is.True);
                Assert.That(outcome.DisengageReason, Is.EqualTo(PassiveImplementSteerService.RunawayWorkingPointErrorReason));
                var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
                Assert.That(diag.RecentDisengages.Any(d => d.Mode == PassiveSteerGuidanceMode.UTurn && d.Reason == PassiveImplementSteerService.RunawayWorkingPointErrorReason), Is.True);
                Assert.That(rig.PsLogger.Entries.Any(e => e.Contains("[PassiveImplementSteer]", StringComparison.Ordinal) && e.Contains(PassiveImplementSteerService.RunawayWorkingPointErrorReason, StringComparison.Ordinal)), Is.True);
                Assert.That(rig.SpyGuidance.CallCount, Is.Zero);
                break;
            }

            case "RunawayWpRecordedPath":
            {
                rig.Store.Tool.MaxWorkingPointErrorM = 0.50;
                var route = Enumerable.Range(0, 100).Select(i => new Vec3(0.0, i * 1.0, 0.0)).ToList();
                rig.Pipeline.SetRecordedPathGuidance(null, route, 0);
                rig.AutoSteer.Engage();
                rig.Pipeline.SetAutoSteerEngaged(true);
                rig.FeedHealthyTrailingStep(15.0, 20.0, 0.0, 0.0, 5.0, t);
                AssertStopAudited(rig, PassiveImplementSteerService.RunawayWorkingPointErrorReason);
                break;
            }

            case "RunawayWpContour":
            {
                rig.Store.Tool.MaxWorkingPointErrorM = 0.50;
                var strip = Enumerable.Range(0, 100).Select(i => new Vec3(0.0, i * 1.0, 0.0)).ToList();
                rig.FeedHealthyTrailingStep(15.0, 20.0, 0.0, 0.0, 5.0, t);
                rig.AutoSteer.Engage();
                rig.Pipeline.SetAutoSteerEngaged(true);
                var outcome = rig.PassiveSteer.SolveContourGuidance(strip, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
                Assert.That(outcome.ShouldDisengage, Is.True);
                Assert.That(outcome.DisengageReason, Is.EqualTo(PassiveImplementSteerService.RunawayWorkingPointErrorReason));
                var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
                Assert.That(diag.RecentDisengages.Any(d => d.Mode == PassiveSteerGuidanceMode.Contour && d.Reason == PassiveImplementSteerService.RunawayWorkingPointErrorReason), Is.True);
                Assert.That(rig.PsLogger.Entries.Any(e => e.Contains("[PassiveImplementSteer]", StringComparison.Ordinal) && e.Contains(PassiveImplementSteerService.RunawayWorkingPointErrorReason, StringComparison.Ordinal)), Is.True);
                Assert.That(rig.SpyGuidance.CallCount, Is.Zero);
                break;
            }

            case "Reverse":
                rig.EngageTrack(NorthAbLine());
                rig.FeedHealthyTrailingStep(0.0, 20.0, 0.0, 0.0, 3.0, t);
                // Move backward 2.0 m along heading 0 -> triggers PoseStep.IsReverse
                rig.FeedHealthyTrailingStep(0.0, 18.0, 0.0, 0.0, 3.0, t + 500L);
                AssertStopAudited(rig, PassiveImplementSteerService.ReverseNotSupportedReason);
                break;

            case "PastEndOfCurve":
                rig.EngageTrack(ShortOpenCurve(60.0));
                rig.FeedHealthyTrailingStep(0.0, 258.0, 0.0, 0.0, 5.0, t);
                rig.FeedHealthyTrailingStep(0.0, 263.0, 0.0, 0.0, 5.0, t + 100L);
                AssertStopAudited(rig, GpsPipelineService.PastEndOfCurveReason);
                break;

            case "RowEnd":
                rig.EngageTrack(NorthAbLine(lengthM: 60.0, isRow: true));
                rig.FeedHealthyTrailingStep(0.0, 58.0, 0.0, 0.0, 5.0, t);
                rig.FeedHealthyTrailingStep(0.0, 62.0, 0.0, 0.0, 5.0, t + 100L);
                AssertStopAudited(rig, GpsPipelineService.RowEndReason);
                break;

            case "RecordedPathEnd":
            {
                var route = Enumerable.Range(0, 41).Select(i => new Vec3(0.0, i * 1.0, 0.0)).ToList();
                rig.Pipeline.SetRecordedPathGuidance(null, route, 0);
                rig.AutoSteer.Engage();
                rig.Pipeline.SetAutoSteerEngaged(true);
                rig.FeedHealthyTrailingStep(0.0, 38.0, 0.0, 0.0, 5.0, t);
                rig.FeedHealthyTrailingStep(0.0, 43.0, 0.0, 0.0, 5.0, t + 100L);
                AssertStopAudited(rig, GpsPipelineService.RecordedPathEndReason);
                break;
            }

            case "ContourEnd":
            {
                var strip = Enumerable.Range(0, 41).Select(i => new Vec3(0.0, i * 1.0, 0.0)).ToList();
                rig.FeedHealthyTrailingStep(0.0, 38.0, 0.0, 0.0, 5.0, t);
                rig.AutoSteer.Engage();
                rig.Pipeline.SetAutoSteerEngaged(true);
                var outcome = rig.PassiveSteer.SolveContourGuidance(strip, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
                Assert.That(outcome.ShouldDisengage, Is.False);
                rig.FeedHealthyTrailingStep(0.0, 43.0, 0.0, 0.0, 5.0, t + 100L);
                outcome = rig.PassiveSteer.SolveContourGuidance(strip, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
                Assert.That(outcome.ShouldDisengage, Is.True);
                Assert.That(outcome.IsAtEndOfTrack, Is.True);
                Assert.That(outcome.DisengageReason, Is.EqualTo(GpsPipelineService.ContourEndReason));
                var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
                Assert.That(diag.RecentDisengages.Any(d => d.Mode == PassiveSteerGuidanceMode.Contour && d.Reason == GpsPipelineService.ContourEndReason), Is.True);
                break;
            }
        }
    }

    [Test]
    public void StopReasonAudit_MaxSteerSpeed_AndNormalization_AlwaysProduceClearLoggedReason()
    {
        using var rig = new AuditRig(ImplementLinkageType.RearMounted, dedicatedRoll: true, receiverSource: ImplementReceiverSourceMode.Disabled);
        rig.Pipeline.SetSimulatorEnabled(false);
        rig.Store.AutoSteer.MaxSteerSpeed = 12.0; // km/h
        rig.EngageTrack(NorthAbLine());

        long t = 1_700_000_000_000L;
        rig.FeedHealthyTrailingStep(0.0, 20.0, 0.0, 0.0, 5.0, t, pushImpl: false); // 18 km/h > 12 km/h
        var res = rig.LastResult;

        // MaxSteerSpeed is enforced in GpsPipelineService.ApplyAutoSteerRules (before PassiveImplementSteerService)
        Assert.Multiple(() =>
        {
            Assert.That(res.IsAutoSteerEngaged, Is.False);
            Assert.That(res.AutoSteerDisengagedThisCycle, Is.True);
            Assert.That(res.DisengageReason, Does.StartWith("AutoSteer disengaged").And.Contain("above maximum steering speed"));
            Assert.That(rig.SpyGuidance.CallCount, Is.Zero);
            Assert.That(rig.PipeLogger.Entries.Any(e => e.Contains("[AutoSteer]", StringComparison.Ordinal) && e.Contains("above maximum steering speed", StringComparison.Ordinal)), Is.True);
            Assert.That(PassiveImplementSteerService.SolverFaultReason, Does.StartWith("AutoSteer disengaged - "));
            Assert.That(PassiveImplementSteerService.EstimatorUnhealthyReason, Does.StartWith("AutoSteer disengaged - "));
        });
    }

    [Test]
    public void RollTransitionAudit_RecordsSensorToBorrowedAndBack_AndTurnEmitsBorrowedRollWarning()
    {
        using var rig = new AuditRig(ImplementLinkageType.Trailing, dedicatedRoll: false, receiverSource: ImplementReceiverSourceMode.Gps2Port, rateHz: 20);
        long t = 1_700_000_000_000L;
        double rollRad = 8.0 * DegToRad;

        // First 4 steps with dedicated implement sensor -> None -> Sensor
        for (int i = 0; i < 4; i++)
        {
            rig.FeedHealthyTrailingStep(0.0, 10.0 + i * 0.5, 0.0, rollRad, 5.0, t + i * 50L, pushImpl: true, implRollSource: ImplementRollSource.Sensor);
        }

        // Next 6 steps without dedicated implement sensor -> Sensor -> BorrowedFromTractor (after tractor track covers implement)
        for (int i = 4; i < 16; i++)
        {
            rig.FeedHealthyTrailingStep(0.0, 10.0 + i * 0.5, 0.0, rollRad, 5.0, t + i * 50L, pushImpl: true, implRollSource: ImplementRollSource.None);
        }

        // Verify SolveTurnGuidance emits borrowed-roll warning when roll is borrowed
        var turnPath = Enumerable.Range(0, 80).Select(i => new Vec3(0.0, 10.0 + i * 0.5, 0.0)).ToList();
        var turnOutcome = rig.PassiveSteer.SolveTurnGuidance(turnPath, isReverse: false, out _);
        Assert.That(turnOutcome.ShouldDisengage, Is.False);
        Assert.That(turnOutcome.StatusMessage, Is.EqualTo(PassiveImplementSteerService.BorrowedRollWarningMessage));

        // Return to dedicated sensor -> BorrowedFromTractor -> Sensor
        for (int i = 16; i < 20; i++)
        {
            rig.FeedHealthyTrailingStep(0.0, 10.0 + i * 0.5, 0.0, rollRad, 5.0, t + i * 50L, pushImpl: true, implRollSource: ImplementRollSource.Sensor);
        }

        var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
        string sysBlock = PassiveImplementSteerReport.Build(rig.PassiveSteer)!;

        Assert.Multiple(() =>
        {
            Assert.That(diag.CyclesRollSensor, Is.GreaterThan(0));
            Assert.That(diag.CyclesRollBorrowed, Is.GreaterThan(0));
            Assert.That(diag.RollTransitionCount, Is.GreaterThanOrEqualTo(2));
            Assert.That(diag.RecentRollTransitions.Any(tr => tr.ToSource == ImplementRollSource.Sensor), Is.True);
            Assert.That(diag.RecentRollTransitions.Any(tr => tr.ToSource == ImplementRollSource.BorrowedFromTractor), Is.True);
            Assert.That(sysBlock, Does.Contain("Roll transitions (oldest first,"));
            Assert.That(rig.PsLogger.Entries.Any(e => e.Contains("Roll source transition:", StringComparison.Ordinal)), Is.True);
        });
    }

    [Test]
    public void RealUm982BenchCapture_ReplaysDeterministicallyWithZeroUnexplainedStopsOrFallback()
    {
        var capturePath = NmeaCapture.Path("um982-gga-vtg-hpr.txt");
        var datagrams = PassiveSteerNmeaReplayAnalyzer.ReadCaptureFile(capturePath);

        var options = new PassiveSteerReplayOptions
        {
            ConfigureRig = store => ConfigureRig(store, ImplementLinkageType.Trailing, dedicatedRoll: true, receiverSource: ImplementReceiverSourceMode.Gps2Port, rateHz: 10),
            Track = NorthAbLine(),
            EngageAutoSteer = true,
            ReEngageAfterDisengage = false,
            SimulatorMode = true
        };

        var r1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(datagrams, options);
        var r2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(datagrams, options);

        bool identical = PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(r1, r2, out var diff);

        Assert.Multiple(() =>
        {
            Assert.That(r1.TotalDatagrams, Is.EqualTo(302));
            Assert.That(r1.BinaryDatagramsSkipped, Is.EqualTo(2));
            Assert.That(r1.TractorCycles, Is.EqualTo(100));
            Assert.That(r1.TractorFallbackCalls, Is.Zero);
            Assert.That(r1.UnexplainedDisengageCount, Is.Zero);
            Assert.That(r1.Disengages, Has.Count.EqualTo(1));
            Assert.That(r1.Disengages[0].Reason, Is.EqualTo(PassiveImplementSteerService.MissingImplementReceiverReason).Or.EqualTo(PassiveImplementSteerService.MissingTractorRtkReason));
            Assert.That(identical, Is.True, $"Replay not deterministic: {diff}");
            Assert.That(r1.SystemInfoDiagnosticBlock, Does.Contain("Passive implement steer:"));
            Assert.That(r1.FormatAuditSummary(), Does.Contain("unexplained 0"));
        });
    }

    [TestCase("Straight8Deg", false)]
    [TestCase("TerraceCurveR40", true)]
    public void SyntheticPaogiCapture_MergedAndDualReplay_AreDeterministicAndProduceTimingAndResiduals(
        string scenarioName,
        bool isTerraceCurve)
    {
        var plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
        var configStore = new ConfigurationStore();
        ConfigureRig(configStore, ImplementLinkageType.Trailing, dedicatedRoll: true, receiverSource: ImplementReceiverSourceMode.Gps2Port, rateHz: 20);
        var chainCfg = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            Wheelbase = configStore.Vehicle.Wheelbase,
            TractorHitchLength = configStore.Vehicle.HitchLength,
            TractorAntennaPivot = configStore.Vehicle.AntennaPivot,
            TractorAntennaHeight = configStore.Vehicle.AntennaHeight,
            MaxSteerAngleDeg = configStore.Vehicle.MaxSteerAngle,
            ImplementHitchLength = configStore.Tool.TrailingHitchLength,
            ToolToPivot = configStore.Tool.TrailingToolToPivotLength,
            WorkingWidth = configStore.Tool.Width,
            ImplementAntennaHeight = configStore.Tool.ImplementAntennaHeight
        };

        var track = isTerraceCurve ? BuildTerraceCurveTrack() : NorthAbLine(400.0);
        var preview = GuidanceLinePreview.FromTrack(track);
        var terrain = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);

        var mergedLines = new List<string> { "# nmea-capture synthetic --include-dest-port ports=9999,2222" };
        var tractorLines = new List<string> { "# nmea-capture tractor" };
        var implLines = new List<string> { "# nmea-capture implement" };

        var chain = new SlidingKinematicChain(chainCfg);
        chain.Reset(0.0, 20.0, 0.0);
        var simEst = new ImplementStateEstimator(chainCfg, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
        var simMpc = new ImplementLineMpcController(chainCfg);
        double dt = 0.05; // 20 Hz
        int totalSteps = 120; // 6 s
        int baseTodMs = 14 * 3_600_000;
        long baseEpochMs = 1_700_000_000_000L;
        double desiredSteerDeg = 0.0;

        for (int i = 0; i < totalSteps; i++)
        {
            double sec = i * dt;
            var slope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var implSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, desiredSteerDeg, Speed12MphMs, slope, implSlope);

            slope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            implSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(
                chainCfg, chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad, slope.CrossSlopeRad);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(
                chainCfg, chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad, implSlope.CrossSlopeRad);

            long epochMs = baseEpochMs + i * 50L;
            var tFix = new SimulatedReceiverFix(epochMs, tAntE, tAntN, 300.0 + slope.ElevationM, slope.ElevationM, chain.State.TractorHeadingRad, slope.CrossSlopeRad, slope.GradeRad, Speed12MphMs, true, ImplementRollSource.Sensor);
            var iFix = new SimulatedReceiverFix(epochMs, iAntE, iAntN, 299.0 + implSlope.ElevationM, implSlope.ElevationM, chain.State.ImplementHeadingRad, implSlope.CrossSlopeRad, implSlope.GradeRad, Speed12MphMs, true, ImplementRollSource.Sensor);
            var snap = simEst.Update(tFix, iFix, desiredSteerDeg, terrainMap: terrain);
            if (snap.IsValid)
            {
                var mpcRes = simMpc.Solve(snap, preview, dt, simEst.TrackMemory, terrain);
                if (mpcRes.IsValid) desiredSteerDeg = mpcRes.CommandedSteerAngleDeg;
            }

            var tSentence = FormatPaogiLine(plane, tAntE, tAntN, 300.0 + slope.ElevationM, Speed12MphMs, chain.State.TractorHeadingRad, slope.CrossSlopeRad, slope.GradeRad, baseTodMs + i * 50);
            var iSentence = FormatPaogiLine(plane, iAntE, iAntN, 299.0 + implSlope.ElevationM, Speed12MphMs, chain.State.ImplementHeadingRad, implSlope.CrossSlopeRad, implSlope.GradeRad, baseTodMs + i * 50);

            string tEsc = tSentence.Replace("\r", "\\r").Replace("\n", "\\n");
            string iEsc = iSentence.Replace("\r", "\\r").Replace("\n", "\\n");

            implLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:2222\t{iEsc}"));
            tractorLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:9999\t{tEsc}"));

            // Emit implement first with destPort->2222, tractor second with destPort->9999
            mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:5000->2222\t{iEsc}"));
            // Split one datagram across two lines to exercise splitter reassembly too
            if (i == 25)
            {
                int mid = tSentence.Length / 2;
                mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:5001->9999\t{tSentence[..mid]}"));
                mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec + 0.001:F4}\t192.168.5.126:5001->9999\t{tSentence[mid..].Replace("\r", "\\r").Replace("\n", "\\n")}"));
            }
            else
            {
                mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:5001->9999\t{tEsc}"));
            }

            if (i == 40)
            {
                mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec + 0.002:F4}\t192.168.5.99:4000->9999\tother 4 bytes de ad be ef"));
            }
        }

        var options = new PassiveSteerReplayOptions
        {
            ConfigureRig = store => ConfigureRig(store, ImplementLinkageType.Trailing, dedicatedRoll: true, receiverSource: ImplementReceiverSourceMode.Gps2Port, rateHz: 20),
            Track = track,
            TerrainSurface = terrain,
            LocalPlane = plane,
            EngageAutoSteer = true,
            WarmupTractorCyclesBeforeEngage = 3,
            ImplementDestinationPort = 2222
        };

        var mergedDatagrams = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(mergedLines);
        var m1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(mergedDatagrams, options);
        var m2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(mergedDatagrams, options);

        var tD = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(tractorLines);
        var iD = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(implLines);
        var dual = PassiveSteerNmeaReplayAnalyzer.ReplayDualCaptures(tD, iD, options);

        bool mergedDeterministic = PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(m1, m2, out var diff);

        Assert.Multiple(() =>
        {
            Assert.That(mergedDeterministic, Is.True, $"[{scenarioName}] Merged replay differed: {diff}");
            Assert.That(m1.BinaryDatagramsSkipped, Is.EqualTo(1));
            Assert.That(m1.TractorCycles, Is.EqualTo(totalSteps));
            Assert.That(m1.TractorFallbackCalls, Is.Zero);
            Assert.That(m1.UnexplainedDisengageCount, Is.Zero);
            Assert.That(m1.Disengages, Is.Empty, $"[{scenarioName}] Unexpected disengage: {string.Join("; ", m1.Disengages.Select(d => d.Reason))}");
            Assert.That(m1.SolverTiming.TotalSolves, Is.GreaterThan(80));
            Assert.That(m1.SolverTiming.MeanSolveTimeMs, Is.LessThan(2.0));
            Assert.That(m1.AllWorkingPointResiduals.SampleCount, Is.GreaterThan(80));
            Assert.That(m1.SystemInfoDiagnosticBlock, Does.Contain("Passive implement steer:").And.Contain("WP residual (all):"));

            Assert.That(dual.TractorCycles, Is.EqualTo(totalSteps));
            Assert.That(dual.TractorFallbackCalls, Is.Zero);
            Assert.That(dual.UnexplainedDisengageCount, Is.Zero);
            Assert.That(dual.Disengages, Is.Empty);
        });
    }

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_WithPhase10aDiagnosticsActive_ZeroHeapAllocations()
    {
        using var rig = new AuditRig(ImplementLinkageType.Trailing, dedicatedRoll: true, receiverSource: ImplementReceiverSourceMode.Gps2Port, rateHz: 50);
        var track = NorthAbLine(1000.0);
        rig.EngageTrack(track);

        var cfg = rig.PassiveSteer.ChainConfig;
        long t = 1_700_000_000_000L;
        double rollRad = 8.0 * DegToRad;
        double rollDeg = 8.0;
        double stepN = Speed12MphMs * 0.02;

        var reusablePos = new Position { Altitude = 301.0, Heading = 0.0, Speed = Speed12MphMs };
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

        void StepDirect(int i)
        {
            double axleN = 20.0 + i * stepN;
            long epochMs = t + i * 20L;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, 0.0, axleN, 0.0, rollRad);
            double iN = axleN - (cfg.TractorHitchLength + cfg.ImplementHitchLength);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, 0.0, iN, 0.0, rollRad);
            rig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                epochMs, iAntE, iAntN, 300.0, 298.0, 0.0, rollRad, 0.0, Speed12MphMs, IsRtkFixed: true, RollSource: ImplementRollSource.Sensor));
            reusableGpsData.UtcEpochMs = epochMs;
            rig.PassiveSteer.UpdateCycle(
                reusableGpsData, reusablePos, activePlane: null,
                tAntE, tAntN, 0.0, rollDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: false);
            _ = rig.PassiveSteer.SolveLineGuidance(track, passNumber: 0, nudgeOffset: 0.0, isHeadingSameWay: true, isReverse: false, youTurnArmedWithPath: false);
        }

        // Warm up estimator, MPC, roll transition tracking, spatial memory buckets, and JIT
        for (int i = 0; i < 60; i++)
        {
            StepDirect(i);
        }

        // Measure 50 consecutive 50 Hz cycles (1 full second)
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 60; i < 110; i++)
        {
            StepDirect(i);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.That(rig.PassiveSteer.GetDiagnosticsSnapshot().SolverTiming.TotalSolves, Is.GreaterThanOrEqualTo(100));
        Assert.That(allocAfter, Is.EqualTo(0L),
            $"Phase 10a diagnostics allocated {allocAfter} B over 50 steady-state 50 Hz cycles");
    }

    private static TrackModel BuildTerraceCurveTrack()
    {
        var pts = new List<Vec3>();
        for (int i = 0; i < 40; i++)
        {
            pts.Add(new Vec3(0.0, i, 0.0));
        }
        double radius = 40.0;
        double cE = radius;
        double cN = 40.0;
        for (int i = 0; i <= 60; i++)
        {
            double phi = (60.0 * DegToRad) * i / 60.0;
            pts.Add(new Vec3(cE - radius * Math.Cos(phi), cN + radius * Math.Sin(phi), phi));
        }
        double endE = cE - radius * Math.Cos(60.0 * DegToRad);
        double endN = cN + radius * Math.Sin(60.0 * DegToRad);
        for (int i = 1; i <= 40; i++)
        {
            pts.Add(new Vec3(endE + Math.Sin(60.0 * DegToRad) * i, endN + Math.Cos(60.0 * DegToRad) * i, 60.0 * DegToRad));
        }
        return new TrackModel
        {
            Name = "Terrace R40",
            Type = TrackType.Curve,
            NoPassOffset = true,
            IsActive = true,
            IsVisible = true,
            Points = pts
        };
    }

    private static string FormatPaogiLine(
        LocalPlane plane,
        double easting,
        double northing,
        double altM,
        double speedMs,
        double headingRad,
        double rollRad,
        double pitchRad,
        int todMs)
    {
        var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(northing, easting));
        int h = (todMs / 3_600_000) % 24;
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

        double knots = speedMs / 0.514444;
        double headingDeg = ImplementJointGeometry.NormalizeAngle(headingRad) * RadToDeg;
        double rollDeg = rollRad * RadToDeg;
        double pitchDeg = pitchRad * RadToDeg;

        string body = string.Format(
            CultureInfo.InvariantCulture,
            "PAOGI,{0},{1:D2}{2:00.0000000},{3},{4:D3}{5:00.0000000},{6},4,18,0.7,{7:F3},0.4,{8:F3},{9:F2},{10:F2},{11:F2},0.0",
            timeStr, latD, latM, latDir, lonD, lonM, lonDir, altM, knots, headingDeg, rollDeg, pitchDeg);

        byte xor = 0;
        foreach (char c in body) xor ^= (byte)c;
        return $"${body}*{xor:X2}\r\n";
    }
}
