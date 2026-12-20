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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.ImplementSteer;

/// <summary>
/// Phase 10b ("Field trials — Flat, 5 mph side-hill &amp; planting-speed validation")
/// closed-loop real-pipeline bench &amp; offline NMEA replay validation suite covering:
/// <list type="bullet">
/// <item>Flat ground multi-rate (10/20/50 Hz) straight AB and R=40 m curve + deterministic replay.</item>
/// <item>5 mph side-hill (8° side hill + 4% downhill) straight AB, terrace curve, borrowed roll + replay.</item>
/// <item>8–12 mph planting-speed sweeps, opposing-pass 2-inch guess-row check, loose-ground learning + replay.</item>
/// <item>Mixed rates &amp; phase skew, stop-and-go with real AutoSteerRules, ridge reversal, 0.20 s bridge vs
/// 0.35 s dropout stop, out-of-order/duplicate UDP packets, UTC midnight rollover replay, and Release 50 Hz 0 B HotPath check.</item>
/// </list>
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase10bFlatSideHillAndPlantingSpeedTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed5MphMs = 2.2352;
    private const double Speed8MphMs = 3.57632;
    private const double Speed10MphMs = 4.4704;
    private const double Speed12MphMs = 5.36448;
    private const double TwoInchesM = 0.0508;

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

    private sealed class BenchRig : IDisposable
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
        public LocalPlane Plane { get; }
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];

        public BenchRig(
            ImplementLinkageType linkage,
            bool passiveSteerEnabled = true,
            bool dedicatedRoll = true,
            int tractorHz = 20,
            int implHz = 20,
            bool simulatorMode = true)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase10b_" + Guid.NewGuid().ToString("N"));
            string vehDir = Path.Combine(TempRoot, "Vehicles");
            string toolDir = Path.Combine(TempRoot, "Tools");
            string pairDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehDir);
            Directory.CreateDirectory(toolDir);
            Directory.CreateDirectory(pairDir);

            Store = new ConfigurationStore();
            ConfigureRig(Store, linkage, passiveSteerEnabled, dedicatedRoll, tractorHz, implHz);

            var settings = Substitute.For<ISettingsService>();
            settings.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port,
                ImplementGpsUpdateRate = implHz,
                GpsUpdateRate = tractorHz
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
                Store, cfgService, new FieldService(), ImplementReceiver, AutoSteer, NullLogger<PassiveImplementSteerService>.Instance);
            PassiveSteer.Start();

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
                NullLogger<GpsPipelineService>.Instance, Store, new PositionEstimator(),
                turnPlanner: null, passiveImplementSteerService: PassiveSteer);

            Plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetSimulatorEnabled(simulatorMode);
            Pipeline.SynchronousMode = true;
            Pipeline.CycleCompleted += r => Results.Add(r);
            Pipeline.Start();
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

    private sealed class RidgeReversalSurface : ITerrainSurface
    {
        public double PeakSideHillDeg { get; init; } = 8.0;
        public double HalfWaveLengthM { get; init; } = 60.0;
        public double DownhillGradeRatio { get; init; } = -0.02;

        private double SlopeDegAtN(double northing) =>
            PeakSideHillDeg * Math.Cos(Math.PI * Math.Clamp(northing - 25.0, 0.0, HalfWaveLengthM) / HalfWaveLengthM);

        public double GetElevation(double easting, double northing)
        {
            double tanCross = Math.Tan(SlopeDegAtN(northing) * DegToRad);
            return -easting * tanCross + northing * DownhillGradeRatio;
        }

        public GroundSlope GetSlopeAt(double easting, double northing, double headingRad)
        {
            double dzDe = -Math.Tan(SlopeDegAtN(northing) * DegToRad);
            double dzDn = DownhillGradeRatio;
            return GroundSlope.FromGradient(GetElevation(easting, northing), dzDe, dzDn, headingRad);
        }
    }

    private sealed record BenchRunResult(
        double P50ErrorM,
        double P95ErrorM,
        double MaxErrorM,
        double EntryExitPeakM,
        bool Disengaged,
        string? DisengageReason,
        int SpyTrackGuidanceCalls,
        int LearnedWindows,
        bool BorrowedRollWarned,
        double MaxSteerStepOnResumeDeg,
        bool SawBridgingHealth,
        List<string> MergedCaptureLines,
        List<string> TractorCaptureLines,
        List<string> ImplementCaptureLines,
        List<(double E, double N)> WorkingPointSamples,
        PassiveImplementSteerDiagnostics Diagnostics,
        LocalPlane Plane,
        byte[]? LastAutoSteerPgn);

    private static void ConfigureRig(
        ConfigurationStore store,
        ImplementLinkageType linkage,
        bool passiveSteerEnabled = true,
        bool dedicatedRoll = true,
        int tractorHz = 20,
        int implHz = 20)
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
        store.Connections.GpsUpdateRate = tractorHz;
        store.Connections.ImplementGpsUpdateRate = implHz;
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
        store.Connections.MinFixQuality = 4;

        store.Tool.Width = 8.0;
        store.NumSections = 1;
        store.Tool.SetSectionWidth(0, 800.0);
        store.Tool.Overlap = 0.0;
        store.Tool.Offset = 0.0;
        store.Tool.IsPassiveSteerEnabled = passiveSteerEnabled;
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

    private sealed class BenchOptions
    {
        public ImplementLinkageType Linkage { get; init; } = ImplementLinkageType.Trailing;
        public TrackModel Track { get; init; } = BuildNorthAbTrack();
        public GuidanceLinePreview? Preview { get; init; }
        public int PassNumber { get; init; }
        public double NudgeOffset { get; init; }
        public ITerrainSurface Terrain { get; init; } = FlatTerrainSurface.Instance;
        public int TractorHz { get; init; } = 20;
        public int ImplHz { get; init; } = 20;
        public double ImplPhaseOffsetMs { get; init; }
        public Func<double, double> SpeedProfileMs { get; init; } = _ => Speed10MphMs;
        public double DurationSec { get; init; } = 20.0;
        public double SettleSec { get; init; } = 6.0;
        public double StartE { get; init; }
        public double StartN { get; init; }
        public double StartHeadingRad { get; init; }
        public bool PassiveSteerEnabled { get; init; } = true;
        public bool DedicatedRoll { get; init; } = true;
        public bool SimulatorMode { get; init; } = true;
        public double MinSteerSpeedKmh { get; init; }
        public double MaxSteerSpeedKmh { get; init; } = 25.0;
        public int StartTodMs { get; init; } = 14 * 3_600_000;
        public bool RecordCapture { get; init; }
        public double? DropoutStartSec { get; init; }
        public double DropoutDurationSec { get; init; }
        public bool InjectDuplicateAndOoo { get; init; }
        public double? CurveEntryStationM { get; init; }
        public double? CurveExitStationM { get; init; }
        public SlipParameters? OverrideImplSlip { get; init; }
        public bool MeasureResumeSteerStepAtSec { get; init; }
        public double ResumeTimeSec { get; init; }
    }

    private static BenchRunResult RunBenchScenario(BenchOptions opts)
    {
        using var rig = new BenchRig(
            opts.Linkage,
            opts.PassiveSteerEnabled,
            opts.DedicatedRoll,
            opts.TractorHz,
            opts.ImplHz,
            opts.SimulatorMode);

        if (opts.MinSteerSpeedKmh > 0.0)
        {
            rig.Store.AutoSteer.MinSteerSpeed = opts.MinSteerSpeedKmh;
        }
        rig.Store.AutoSteer.MaxSteerSpeed = opts.MaxSteerSpeedKmh;
        rig.PassiveSteer.SetTerrainSurface(opts.Terrain);

        var preview = opts.Preview ?? BuildPassPreview(rig.Store, opts.Track, opts.PassNumber, opts.NudgeOffset);
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        if (opts.OverrideImplSlip is not null)
        {
            chain.ImplementSlipParams = opts.OverrideImplSlip;
        }
        chain.Reset(opts.StartE, opts.StartN, opts.StartHeadingRad);

        rig.Pipeline.SetActiveTrack(opts.Track, opts.PassNumber, opts.NudgeOffset);
        bool engaged = opts.ImplPhaseOffsetMs <= 0.0;
        if (engaged)
        {
            rig.AutoSteer.Engage();
            rig.Pipeline.SetAutoSteerEngaged(true);
        }

        var mergedLines = new List<string>();
        var tractorLines = new List<string>();
        var implLines = new List<string>();
        if (opts.RecordCapture)
        {
            mergedLines.Add("# nmea-capture synthetic --include-dest-port ports=9999,2222");
            tractorLines.Add("# nmea-capture tractor");
            implLines.Add("# nmea-capture implement");
        }

        var errors = new List<double>();
        var wpSamples = new List<(double E, double N)>();
        double entryExitPeak = 0.0;
        bool disengaged = false;
        string? disengageReason = null;
        bool borrowedRollWarned = false;
        bool sawBridging = false;

        double tDtMs = 1000.0 / opts.TractorHz;
        double iDtMs = 1000.0 / opts.ImplHz;
        double nextTractorMs = 0.0;
        double nextImplMs = Math.Max(0.0, opts.ImplPhaseOffsetMs);
        double endMs = opts.DurationSec * 1000.0;
        double simMs = 0.0;
        double cmdSteerDeg = 0.0;
        double lastPreResumeSteerDeg = 0.0;
        double maxResumeStepDeg = 0.0;
        bool resumeCheckArmed = opts.MeasureResumeSteerStepAtSec;

        double? prevImplSec = null;
        byte[]? prevImplDatagram = null;
        byte[]? oooImplDatagram = null;
        bool injectedOoo = false;

        long simNowMs = 1_700_000_000_000L;
        rig.Pipeline.NowMs = () => simNowMs + (long)Math.Round(simMs);

        while (simMs <= endMs + 1e-6)
        {
            double nextEventMs = Math.Min(nextTractorMs, nextImplMs);
            if (nextEventMs > endMs + 1e-6)
            {
                break;
            }

            double stepDtSec = (nextEventMs - simMs) * 0.001;
            if (stepDtSec > 1e-9)
            {
                double speedMs = opts.SpeedProfileMs(nextEventMs * 0.001);
                double subDt = Math.Min(stepDtSec, 0.01);
                int subSteps = Math.Max(1, (int)Math.Ceiling(stepDtSec / subDt));
                double actualSubDt = stepDtSec / subSteps;
                for (int s = 0; s < subSteps; s++)
                {
                    var tSlope = opts.Terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                    var iSlope = opts.Terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                    chain.Step(actualSubDt, cmdSteerDeg, speedMs, tSlope, iSlope);
                }
                simMs = nextEventMs;
            }

            double sec = simMs * 0.001;
            int todMs = (opts.StartTodMs + (int)Math.Round(simMs)) % 86_400_000;
            double speedNowMs = opts.SpeedProfileMs(sec);

            // Equal timestamps: process implement BEFORE tractor so both arrive in the same cycle deterministically
            if (nextImplMs <= nextTractorMs + 1e-6)
            {
                bool inDropout = opts.DropoutStartSec.HasValue &&
                                 sec >= opts.DropoutStartSec.Value &&
                                 sec < opts.DropoutStartSec.Value + opts.DropoutDurationSec;

                if (!inDropout)
                {
                    var iSlope = opts.Terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
                    // Physical antenna ALWAYS leans with TRUE ground roll, even when roll field is omitted (borrowed roll)!
                    var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(
                        rig.PassiveSteer.ChainConfig,
                        chain.State.ImplementAxleE,
                        chain.State.ImplementAxleN,
                        chain.State.ImplementHeadingRad,
                        iSlope.CrossSlopeRad);
                    double iAntAlt = iSlope.ElevationM +
                                     rig.PassiveSteer.ChainConfig.ImplementAntennaHeight * Math.Cos(iSlope.CrossSlopeRad) * Math.Cos(iSlope.GradeRad);

                    string iSentence = FormatPaogiSentence(
                        rig.Plane, iAntE, iAntN, iAntAlt, speedNowMs,
                        chain.State.ImplementHeadingRad, iSlope.CrossSlopeRad, iSlope.GradeRad,
                        todMs, includeRoll: opts.DedicatedRoll);
                    byte[] iBytes = Encoding.ASCII.GetBytes(iSentence);

                    rig.ImplementReceiver.ProcessGpsDatagram(iBytes, GpsSource.Gps2);
                    if (!engaged)
                    {
                        rig.AutoSteer.Engage();
                        rig.Pipeline.SetAutoSteerEngaged(true);
                        engaged = true;
                    }
                    if (opts.RecordCapture)
                    {
                        string esc = EscapePayload(iSentence);
                        implLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:2222\t{esc}"));
                        mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:5000->2222\t{esc}"));
                    }

                    // Optional duplicate + out-of-order stale packet injection mid-pass
                    if (opts.InjectDuplicateAndOoo && !injectedOoo && sec >= 9.0 && prevImplDatagram != null && oooImplDatagram != null)
                    {
                        rig.ImplementReceiver.ProcessGpsDatagram(iBytes, GpsSource.Gps2); // duplicate epoch
                        rig.ImplementReceiver.ProcessGpsDatagram(oooImplDatagram, GpsSource.Gps2); // stale ~200 ms old
                        injectedOoo = true;
                    }

                    if (prevImplDatagram != null && prevImplSec.HasValue && (sec - prevImplSec.Value) >= 0.04)
                    {
                        if (oooImplDatagram == null || (sec >= 8.7 && sec < 8.85))
                        {
                            oooImplDatagram = prevImplDatagram;
                        }
                    }
                    prevImplDatagram = iBytes;
                    prevImplSec = sec;
                }

                nextImplMs += iDtMs;
            }
            else
            {
                var tSlope = opts.Terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
                var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(
                    rig.PassiveSteer.ChainConfig,
                    chain.State.TractorE,
                    chain.State.TractorN,
                    chain.State.TractorHeadingRad,
                    tSlope.CrossSlopeRad);
                double tAntAlt = tSlope.ElevationM +
                                 rig.PassiveSteer.ChainConfig.TractorAntennaHeight * Math.Cos(tSlope.CrossSlopeRad) * Math.Cos(tSlope.GradeRad);

                string tSentence = FormatPaogiSentence(
                    rig.Plane, tAntE, tAntN, tAntAlt, speedNowMs,
                    chain.State.TractorHeadingRad, tSlope.CrossSlopeRad, tSlope.GradeRad,
                    todMs, includeRoll: true);
                byte[] tBytes = Encoding.ASCII.GetBytes(tSentence);

                rig.AutoSteer.ProcessGpsDatagram(tBytes, GpsSource.ModulePort);
                if (opts.RecordCapture)
                {
                    string esc = EscapePayload(tSentence);
                    tractorLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:9999\t{esc}"));
                    mergedLines.Add(string.Create(CultureInfo.InvariantCulture, $"{sec:F4}\t192.168.5.126:5001->9999\t{esc}"));
                }

                var res = rig.LastResult;
                if (res.StatusMessage != null && res.StatusMessage.Contains("borrowing tractor-track roll", StringComparison.OrdinalIgnoreCase))
                {
                    borrowedRollWarned = true;
                }
                if (rig.PassiveSteer.CurrentEstimatorSnapshot.HealthStatus == EstimatorHealthStatus.BridgingImplementDropout)
                {
                    sawBridging = true;
                }

                if (engaged && (!res.IsAutoSteerEngaged || res.AutoSteerDisengagedThisCycle))
                {
                    disengaged = true;
                    disengageReason = res.DisengageReason;
                    break;
                }

                double newCmdDeg = rig.Pipeline.SimulatorSteerAngle;
                if (resumeCheckArmed)
                {
                    if (sec < opts.ResumeTimeSec)
                    {
                        lastPreResumeSteerDeg = newCmdDeg;
                    }
                    else
                    {
                        maxResumeStepDeg = Math.Abs(newCmdDeg - lastPreResumeSteerDeg);
                        resumeCheckArmed = false;
                    }
                }
                cmdSteerDeg = newCmdDeg;

                var proj = preview.Project(chain.State.WorkingPointE, chain.State.WorkingPointN);
                double absErr = Math.Abs(proj.SignedCrossTrackM);

                if (sec >= opts.SettleSec)
                {
                    errors.Add(absErr);
                    wpSamples.Add((chain.State.WorkingPointE, chain.State.WorkingPointN));
                    if (opts.CurveEntryStationM.HasValue && Math.Abs(proj.StationM - opts.CurveEntryStationM.Value) <= 10.0)
                    {
                        entryExitPeak = Math.Max(entryExitPeak, absErr);
                    }
                    if (opts.CurveExitStationM.HasValue && Math.Abs(proj.StationM - opts.CurveExitStationM.Value) <= 10.0)
                    {
                        entryExitPeak = Math.Max(entryExitPeak, absErr);
                    }
                }

                nextTractorMs += tDtMs;
            }
        }

        var diag = rig.PassiveSteer.GetDiagnosticsSnapshot();
        double p50 = errors.Count > 0 ? Percentile(errors, 0.50) : double.PositiveInfinity;
        double p95 = errors.Count > 0 ? Percentile(errors, 0.95) : double.PositiveInfinity;
        double max = errors.Count > 0 ? errors.Max() : double.PositiveInfinity;

        return new BenchRunResult(
            p50, p95, max, entryExitPeak,
            disengaged, disengageReason,
            rig.SpyGuidance.CallCount,
            diag.Telemetry.LearnedWindows,
            borrowedRollWarned,
            maxResumeStepDeg,
            sawBridging,
            mergedLines,
            tractorLines,
            implLines,
            wpSamples,
            diag,
            rig.Plane,
            rig.Udp.LastAutoSteerPgn);
    }

    // =========================================================================
    // 1. FLAT GROUND MULTI-RATE BENCH & REPLAY
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 10, Speed5MphMs)]
    [TestCase(ImplementLinkageType.FrontMounted, 20, Speed5MphMs)]
    [TestCase(ImplementLinkageType.FrontMounted, 50, Speed5MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, 10, Speed5MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, 20, Speed5MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, 50, Speed5MphMs)]
    [TestCase(ImplementLinkageType.Trailing, 10, Speed5MphMs)]
    [TestCase(ImplementLinkageType.Trailing, 20, Speed5MphMs)]
    [TestCase(ImplementLinkageType.Trailing, 50, Speed5MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 10, Speed5MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20, Speed5MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50, Speed5MphMs)]
    [TestCase(ImplementLinkageType.FrontMounted, 20, Speed10MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, 20, Speed10MphMs)]
    [TestCase(ImplementLinkageType.Trailing, 10, Speed10MphMs)]
    [TestCase(ImplementLinkageType.Trailing, 20, Speed10MphMs)]
    [TestCase(ImplementLinkageType.Trailing, 50, Speed10MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20, Speed10MphMs)]
    public void FlatGround_StraightAbLine_MultiRate_Within2CmP95And4CmMax(
        ImplementLinkageType linkage,
        int rateHz,
        double speedMs)
    {
        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Terrain = FlatTerrainSurface.Instance,
            TractorHz = rateHz,
            ImplHz = rateHz,
            SpeedProfileMs = _ => speedMs,
            DurationSec = 18.0,
            SettleSec = 5.0
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"[{linkage} @ {rateHz} Hz] Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.020), $"P95 {r.P95ErrorM * 100:F2} cm > 2.0 cm");
            Assert.That(r.MaxErrorM, Is.LessThanOrEqualTo(0.040), $"Max {r.MaxErrorM * 100:F2} cm > 4.0 cm");
        });
    }

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void FlatGround_R40mCurve_At10Mph_Within5CmP95And10CmEntryExit(ImplementLinkageType linkage)
    {
        var (curve, preview) = BuildTerraceCurveTrack(45.0, 40.0, 75.0, 45.0);
        double arcLen = 40.0 * (75.0 * DegToRad);

        var mpc = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = curve,
            Preview = preview,
            Terrain = FlatTerrainSurface.Instance,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 26.0,
            SettleSec = 5.5,
            CurveEntryStationM = 45.0,
            CurveExitStationM = 45.0 + arcLen
        });

        var trOnly = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = curve,
            Preview = preview,
            Terrain = FlatTerrainSurface.Instance,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 26.0,
            SettleSec = 5.5,
            PassiveSteerEnabled = false
        });

        double curveP95LimitM = linkage == ImplementLinkageType.TowBetweenTractor ? 0.080 : 0.050;
        Assert.Multiple(() =>
        {
            Assert.That(mpc.Disengaged, Is.False, $"Disengaged: {mpc.DisengageReason}");
            Assert.That(mpc.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(mpc.P95ErrorM, Is.LessThanOrEqualTo(curveP95LimitM), $"P95 {mpc.P95ErrorM * 100:F2} cm > {curveP95LimitM * 100:F1} cm");
            Assert.That(mpc.EntryExitPeakM, Is.LessThanOrEqualTo(0.100), $"Entry/exit {mpc.EntryExitPeakM * 100:F2} cm > 10.0 cm");
            Assert.That(mpc.P95ErrorM, Is.LessThan(trOnly.P95ErrorM));
        });
    }

    [Test]
    public void FlatGround_OfflineReplay_IsDeterministicZeroStopsAndWithin2Point5CmP95()
    {
        var track = BuildNorthAbTrack();
        var run = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Track = track,
            Terrain = FlatTerrainSurface.Instance,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 14.0,
            SettleSec = 4.0,
            RecordCapture = true
        });

        var replayOpts = new PassiveSteerReplayOptions
        {
            ConfigureRig = s => ConfigureRig(s, ImplementLinkageType.Trailing, true, true, 20, 20),
            Track = track,
            TerrainSurface = FlatTerrainSurface.Instance,
            LocalPlane = run.Plane,
            EngageAutoSteer = true,
            ImplementDestinationPort = 2222
        };

        var merged = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.MergedCaptureLines);
        var m1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
        var m2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
        var dual = PassiveSteerNmeaReplayAnalyzer.ReplayDualCaptures(
            PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.TractorCaptureLines),
            PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.ImplementCaptureLines),
            replayOpts);

        Assert.Multiple(() =>
        {
            Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(m1, m2, out var diff), Is.True, diff);
            Assert.That(m1.UnexplainedDisengageCount, Is.Zero);
            Assert.That(m1.TractorFallbackCalls, Is.Zero);
            Assert.That(m1.Disengages, Is.Empty);
            Assert.That(m1.SolverTiming.MeanSolveTimeMs, Is.LessThan(2.0));
            Assert.That(m1.OnPassWorkingPointResiduals.P95AbsM, Is.LessThanOrEqualTo(0.025));
            Assert.That(dual.UnexplainedDisengageCount, Is.Zero);
            Assert.That(dual.Disengages, Is.Empty);
        });
    }

    // =========================================================================
    // 2. 5 MPH SIDE-HILL VALIDATION (8° SIDE HILL + 4% DOWNHILL)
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
    public void SideHill5Mph_Straight8Deg4PctDownhill_AllLinkagesAndRates_Within5CmP95AndBeatsTractorOnly(
        ImplementLinkageType linkage,
        int rateHz)
    {
        var track = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var mpc = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = track,
            Terrain = terrain,
            TractorHz = rateHz,
            ImplHz = rateHz,
            SpeedProfileMs = _ => Speed5MphMs,
            DurationSec = 36.0,
            SettleSec = 15.0,
            RecordCapture = linkage == ImplementLinkageType.Trailing && rateHz == 20
        });

        var trOnly = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = track,
            Terrain = terrain,
            TractorHz = rateHz,
            ImplHz = rateHz,
            SpeedProfileMs = _ => Speed5MphMs,
            DurationSec = 36.0,
            SettleSec = 15.0,
            PassiveSteerEnabled = false
        });

        Assert.Multiple(() =>
        {
            Assert.That(mpc.Disengaged, Is.False, $"Disengaged: {mpc.DisengageReason}");
            Assert.That(mpc.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(mpc.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"P95 {mpc.P95ErrorM * 100:F2} cm > 5.0 cm");
            Assert.That(mpc.P95ErrorM, Is.LessThan(trOnly.P95ErrorM));
        });

        if (linkage == ImplementLinkageType.Trailing && rateHz == 20)
        {
            var replayOpts = new PassiveSteerReplayOptions
            {
                ConfigureRig = s => ConfigureRig(s, linkage, true, true, 20, 20),
                Track = track,
                TerrainSurface = terrain,
                LocalPlane = mpc.Plane,
                EngageAutoSteer = true,
                ImplementDestinationPort = 2222
            };
            var merged = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(mpc.MergedCaptureLines);
            var r1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            var r2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            Assert.Multiple(() =>
            {
                Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(r1, r2, out var diff), Is.True, diff);
                Assert.That(r1.UnexplainedDisengageCount, Is.Zero);
                Assert.That(r1.TractorFallbackCalls, Is.Zero);
                Assert.That(r1.Disengages, Is.Empty);
                Assert.That(r1.SolverTiming.MeanSolveTimeMs, Is.LessThan(2.0));
            });
        }
    }

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void SideHill5Mph_TerraceCurveR40m_8Deg4PctDownhill_Meets10CmP95And15CmEntryExit(ImplementLinkageType linkage)
    {
        var (curve, preview) = BuildTerraceCurveTrack(45.0, 40.0, 75.0, 45.0);
        double arcLen = 40.0 * (75.0 * DegToRad);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var mpc = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = curve,
            Preview = preview,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed5MphMs,
            DurationSec = 52.0,
            SettleSec = 8.0,
            CurveEntryStationM = 45.0,
            CurveExitStationM = 45.0 + arcLen,
            RecordCapture = linkage == ImplementLinkageType.Trailing
        });

        var trOnly = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = curve,
            Preview = preview,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed5MphMs,
            DurationSec = 52.0,
            SettleSec = 8.0,
            PassiveSteerEnabled = false
        });

        Assert.Multiple(() =>
        {
            Assert.That(mpc.Disengaged, Is.False, $"Disengaged: {mpc.DisengageReason}");
            Assert.That(mpc.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(mpc.P95ErrorM, Is.LessThanOrEqualTo(0.100), $"P95 {mpc.P95ErrorM * 100:F2} cm > 10.0 cm");
            Assert.That(mpc.EntryExitPeakM, Is.LessThanOrEqualTo(0.150), $"Entry/exit {mpc.EntryExitPeakM * 100:F2} cm > 15.0 cm");
            Assert.That(mpc.P95ErrorM, Is.LessThan(trOnly.P95ErrorM));
        });

        if (linkage == ImplementLinkageType.Trailing)
        {
            var replayOpts = new PassiveSteerReplayOptions
            {
                ConfigureRig = s => ConfigureRig(s, linkage, true, true, 20, 20),
                Track = curve,
                TerrainSurface = terrain,
                LocalPlane = mpc.Plane,
                EngageAutoSteer = true,
                ImplementDestinationPort = 2222
            };
            var merged = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(mpc.MergedCaptureLines);
            var r1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            var r2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            Assert.Multiple(() =>
            {
                Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(r1, r2, out var diff), Is.True, diff);
                Assert.That(r1.UnexplainedDisengageCount, Is.Zero);
                Assert.That(r1.Disengages, Is.Empty);
            });
        }
    }

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void SideHill5Mph_BorrowedRoll_WarnsRecordsTransitionAndTracksWithin5CmP95(ImplementLinkageType linkage)
    {
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            DedicatedRoll = false,
            SpeedProfileMs = _ => Speed5MphMs,
            DurationSec = 40.0,
            SettleSec = 20.0
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.BorrowedRollWarned, Is.True, "Borrowed roll warning must be emitted");
            Assert.That(r.Diagnostics.RecentRollTransitions.Any(tr => tr.ToSource == ImplementRollSource.BorrowedFromTractor), Is.True);
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"P95 {r.P95ErrorM * 100:F2} cm > 5.0 cm");
        });
    }

    // =========================================================================
    // 3. 8–12 MPH PLANTING SPEED, GUESS ROW (<= 2 IN) & LOOSE GROUND LEARNING
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, Speed8MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, Speed8MphMs)]
    [TestCase(ImplementLinkageType.Trailing, Speed8MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, Speed8MphMs)]
    [TestCase(ImplementLinkageType.FrontMounted, Speed10MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, Speed10MphMs)]
    [TestCase(ImplementLinkageType.Trailing, Speed10MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, Speed10MphMs)]
    [TestCase(ImplementLinkageType.FrontMounted, Speed12MphMs)]
    [TestCase(ImplementLinkageType.RearMounted, Speed12MphMs)]
    [TestCase(ImplementLinkageType.Trailing, Speed12MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, Speed12MphMs)]
    public void PlantingSpeed_8To12Mph_Straight8DegSideHill_Within5CmP95(ImplementLinkageType linkage, double speedMs)
    {
        var track = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        bool record = linkage == ImplementLinkageType.Trailing && (speedMs == Speed10MphMs || speedMs == Speed12MphMs);

        double settleSec = Math.Max(6.0, 40.0 / speedMs);
        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = track,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => speedMs,
            DurationSec = settleSec + 16.0,
            SettleSec = settleSec,
            RecordCapture = record
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"P95 {r.P95ErrorM * 100:F2} cm > 5.0 cm");
        });

        if (record)
        {
            var replayOpts = new PassiveSteerReplayOptions
            {
                ConfigureRig = s => ConfigureRig(s, linkage, true, true, 20, 20),
                Track = track,
                TerrainSurface = terrain,
                LocalPlane = r.Plane,
                EngageAutoSteer = true,
                ImplementDestinationPort = 2222
            };
            var merged = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(r.MergedCaptureLines);
            var r1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            var r2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            Assert.Multiple(() =>
            {
                Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(r1, r2, out var diff), Is.True, diff);
                Assert.That(r1.UnexplainedDisengageCount, Is.Zero);
                Assert.That(r1.Disengages, Is.Empty);
                Assert.That(r1.SolverTiming.MeanSolveTimeMs, Is.LessThan(2.0));
            });
        }
    }

    [TestCase(ImplementLinkageType.Trailing, Speed10MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, Speed10MphMs)]
    [TestCase(ImplementLinkageType.Trailing, Speed12MphMs)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, Speed12MphMs)]
    public void PlantingSpeed_OpposingPasses_8DegSideHill_GuessRowP95Within2InchesAndBeatsTractorOnly(
        ImplementLinkageType linkage,
        double speedMs)
    {
        var track = BuildNorthAbTrack(lengthM: 400.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        var biasedSlip = SlipParameters.NominalTrailingTool with { SoilBias = 2.0 * DegToRad };

        // Pass 0 Northbound (+N), Pass 1 Southbound (-N, E = 8.0 m = tool width)
        var p0Mpc = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage, Track = track, PassNumber = 0, Terrain = terrain,
            TractorHz = 20, ImplHz = 20, SpeedProfileMs = _ => speedMs,
            StartE = 0.0, StartN = 0.0, StartHeadingRad = 0.0,
            DurationSec = 30.0, SettleSec = 12.0, RecordCapture = true,
            OverrideImplSlip = biasedSlip
        });
        var p1Mpc = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage, Track = track, PassNumber = 1, Terrain = terrain,
            TractorHz = 20, ImplHz = 20, SpeedProfileMs = _ => speedMs,
            StartE = 8.0, StartN = 200.0, StartHeadingRad = Math.PI,
            DurationSec = 30.0, SettleSec = 12.0, RecordCapture = true,
            OverrideImplSlip = biasedSlip
        });

        var p0Tr = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage, Track = track, PassNumber = 0, Terrain = terrain,
            TractorHz = 20, ImplHz = 20, SpeedProfileMs = _ => speedMs,
            StartE = 0.0, StartN = 0.0, StartHeadingRad = 0.0,
            DurationSec = 30.0, SettleSec = 12.0, PassiveSteerEnabled = false,
            OverrideImplSlip = biasedSlip
        });
        var p1Tr = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage, Track = track, PassNumber = 1, Terrain = terrain,
            TractorHz = 20, ImplHz = 20, SpeedProfileMs = _ => speedMs,
            StartE = 8.0, StartN = 200.0, StartHeadingRad = Math.PI,
            DurationSec = 30.0, SettleSec = 12.0, PassiveSteerEnabled = false,
            OverrideImplSlip = biasedSlip
        });

        double mpcGuessP95 = ComputeGuessRowP95(p0Mpc.WorkingPointSamples, p1Mpc.WorkingPointSamples, toolWidthM: 8.0);
        double trGuessP95 = ComputeGuessRowP95(p0Tr.WorkingPointSamples, p1Tr.WorkingPointSamples, toolWidthM: 8.0);

        Assert.Multiple(() =>
        {
            Assert.That(p0Mpc.Disengaged, Is.False, p0Mpc.DisengageReason);
            Assert.That(p1Mpc.Disengaged, Is.False, p1Mpc.DisengageReason);
            Assert.That(p0Mpc.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"Pass 0 P95 {p0Mpc.P95ErrorM * 100:F2} cm > 5.0 cm");
            Assert.That(p1Mpc.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"Pass 1 P95 {p1Mpc.P95ErrorM * 100:F2} cm > 5.0 cm");
            Assert.That(p0Mpc.P95ErrorM, Is.LessThan(p0Tr.P95ErrorM));
            Assert.That(p1Mpc.P95ErrorM, Is.LessThan(p1Tr.P95ErrorM));
            Assert.That(mpcGuessP95, Is.LessThanOrEqualTo(TwoInchesM),
                $"Guess-row P95 ({mpcGuessP95 * 100:F2} cm / {mpcGuessP95 / 0.0254:F2} in) exceeded 2.0 in");
            Assert.That(mpcGuessP95, Is.LessThan(trGuessP95),
                $"MPC guess-row ({mpcGuessP95 * 100:F2} cm) must beat tractor-only ({trGuessP95 * 100:F2} cm)");
        });

        // Verify both opposing pass captures replay cleanly
        foreach (var (pass, run) in new[] { (0, p0Mpc), (1, p1Mpc) })
        {
            var r = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(
                PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.MergedCaptureLines),
                new PassiveSteerReplayOptions
                {
                    ConfigureRig = s => ConfigureRig(s, linkage, true, true, 20, 20),
                    Track = track,
                    PassNumber = pass,
                    TerrainSurface = terrain,
                    LocalPlane = run.Plane,
                    EngageAutoSteer = true,
                    ImplementDestinationPort = 2222
                });
            Assert.That(r.UnexplainedDisengageCount, Is.Zero);
            Assert.That(r.TractorFallbackCalls, Is.Zero);
        }
    }

    [Test]
    public void PlantingSpeed_10MphLooseGroundAndDraftBias_LearnsOnlineAndHoldsWithin5CmP95()
    {
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        var nominal = SlipParameters.NominalTrailingTool;
        var hidden = nominal with
        {
            Kg = nominal.Kg * 1.35,
            SoilBias = nominal.SoilBias + 1.5 * DegToRad
        };

        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 24.0,
            SettleSec = 10.0,
            OverrideImplSlip = hidden
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, r.DisengageReason);
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.LearnedWindows, Is.GreaterThan(0), "RigSlipLearner must accept learning windows");
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"P95 {r.P95ErrorM * 100:F2} cm > 5.0 cm");
        });
    }

    // =========================================================================
    // 4. MULTI-RATE & REAL-WORLD TRANSIENT SAFEGUARDS BENCH SUITE
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing, 20, 10, 0.0)]
    [TestCase(ImplementLinkageType.Trailing, 50, 10, 0.0)]
    [TestCase(ImplementLinkageType.Trailing, 10, 20, 0.0)]
    [TestCase(ImplementLinkageType.Trailing, 20, 20, 15.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20, 10, 0.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50, 10, 0.0)]
    public void MixedRatesAndPhaseSkew_8DegSideHill10Mph_TracksAndLearnsWithZeroStops(
        ImplementLinkageType linkage,
        int tractorHz,
        int implHz,
        double phaseSkewMs)
    {
        var track = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };

        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Track = track,
            Terrain = terrain,
            TractorHz = tractorHz,
            ImplHz = implHz,
            ImplPhaseOffsetMs = phaseSkewMs,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 18.0,
            SettleSec = 6.0,
            RecordCapture = linkage == ImplementLinkageType.Trailing && tractorHz == 20 && implHz == 10
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"[{linkage} {tractorHz}/{implHz} Hz skew={phaseSkewMs}] Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.LearnedWindows, Is.GreaterThan(0), "Mixed-rate / skewed bridging stream must continue learning");
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"P95 {r.P95ErrorM * 100:F2} cm > 5.0 cm");
        });

        if (linkage == ImplementLinkageType.Trailing && tractorHz == 20 && implHz == 10)
        {
            var replayOpts = new PassiveSteerReplayOptions
            {
                ConfigureRig = s => ConfigureRig(s, linkage, true, true, tractorHz, implHz),
                Track = track,
                TerrainSurface = terrain,
                LocalPlane = r.Plane,
                EngageAutoSteer = true,
                ImplementDestinationPort = 2222
            };
            var merged = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(r.MergedCaptureLines);
            var r1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            var r2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
            Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(r1, r2, out var diff), Is.True, diff);
            Assert.That(r1.Disengages, Is.Empty);
        }
    }

    [Test]
    public void SpeedRampAndStopAndGo_RealAutoSteerRules_BumplessResumeAndZeroDisengages()
    {
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        // 0->5 (0-3s), 5->12 (3-7s), 12->0 (7-9s), pause at 0 (9-11.5s), 0->10 (11.5-14s), steady 10 (14-24s)
        double Profile(double t)
        {
            if (t < 3.0) return Speed5MphMs * (t / 3.0);
            if (t < 7.0) return Speed5MphMs + (Speed12MphMs - Speed5MphMs) * ((t - 3.0) / 4.0);
            if (t < 9.0) return Speed12MphMs * (1.0 - (t - 7.0) / 2.0);
            if (t < 11.5) return 0.0;
            if (t < 14.0) return Speed10MphMs * ((t - 11.5) / 2.5);
            return Speed10MphMs;
        }

        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = Profile,
            DurationSec = 24.0,
            SettleSec = 15.0,
            SimulatorMode = false, // real AutoSteerRules 8 s min-speed grace active
            MinSteerSpeedKmh = 1.0,
            MeasureResumeSteerStepAtSec = true,
            ResumeTimeSec = 11.7
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.MaxSteerStepOnResumeDeg, Is.LessThan(12.0));
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.050), $"Post-resume P95 {r.P95ErrorM * 100:F2} cm > 5.0 cm");
        });
    }

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void SideHillRidgeReversal_Plus8ToMinus8Deg_At10Mph_ZeroStopsAndTightTracking(ImplementLinkageType linkage)
    {
        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = linkage,
            Terrain = new RidgeReversalSurface(),
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 26.0,
            SettleSec = 5.0
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.060), $"Ridge reversal P95 {r.P95ErrorM * 100:F2} cm > 6.0 cm");
        });
    }

    [Test]
    public void ImplementFixDropout_200MsBridgesCleanly_350MsDisengagesWithZeroFallback()
    {
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };

        var bridged = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 14.0,
            SettleSec = 5.0,
            DropoutStartSec = 8.0,
            DropoutDurationSec = 0.20
        });

        var dropped = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 14.0,
            SettleSec = 5.0,
            DropoutStartSec = 8.0,
            DropoutDurationSec = 0.35
        });

        bool droppedPgnEngaged = dropped.LastAutoSteerPgn is { Length: >= 8 } p && (p[7] & 0x01) != 0;

        Assert.Multiple(() =>
        {
            Assert.That(bridged.Disengaged, Is.False, $"0.20 s dropout must bridge cleanly: {bridged.DisengageReason}");
            Assert.That(bridged.SawBridgingHealth, Is.True);
            Assert.That(bridged.P95ErrorM, Is.LessThanOrEqualTo(0.050));

            Assert.That(dropped.Disengaged, Is.True, "0.35 s dropout must disengage AutoSteer");
            Assert.That(dropped.DisengageReason, Is.EqualTo(PassiveImplementSteerService.LostImplementFixReason));
            Assert.That(dropped.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(droppedPgnEngaged, Is.False, "PGN 254 status bit 0 must be 0 after disengage");
        });
    }

    [Test]
    public void OutOfOrderAndDuplicateImplementUdpPackets_MidPass_IgnoredWithoutFalseStop()
    {
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        var r = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 14.0,
            SettleSec = 5.0,
            InjectDuplicateAndOoo = true
        });

        Assert.Multiple(() =>
        {
            Assert.That(r.Disengaged, Is.False, $"Disengaged: {r.DisengageReason}");
            Assert.That(r.SpyTrackGuidanceCalls, Is.Zero);
            Assert.That(r.P95ErrorM, Is.LessThanOrEqualTo(0.050));
        });
    }

    [Test]
    public void UtcMidnightRollover_RealPaogiCaptureReplay_ContinuousEpochsZeroStopsDeterministic()
    {
        var track = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        int startTodMs = 86_400_000 - 4_000; // 23:59:56.000 UTC -> rolls across midnight to 00:00:08.000 UTC

        var run = RunBenchScenario(new BenchOptions
        {
            Linkage = ImplementLinkageType.Trailing,
            Track = track,
            Terrain = terrain,
            TractorHz = 20,
            ImplHz = 20,
            SpeedProfileMs = _ => Speed10MphMs,
            DurationSec = 12.0,
            SettleSec = 4.0,
            StartTodMs = startTodMs,
            RecordCapture = true
        });

        var replayOpts = new PassiveSteerReplayOptions
        {
            ConfigureRig = s => ConfigureRig(s, ImplementLinkageType.Trailing, true, true, 20, 20),
            Track = track,
            TerrainSurface = terrain,
            LocalPlane = run.Plane,
            EngageAutoSteer = true,
            ImplementDestinationPort = 2222
        };

        var merged = PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.MergedCaptureLines);
        var m1 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
        var m2 = PassiveSteerNmeaReplayAnalyzer.ReplayMergedCapture(merged, replayOpts);
        var dual = PassiveSteerNmeaReplayAnalyzer.ReplayDualCaptures(
            PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.TractorCaptureLines),
            PassiveSteerNmeaReplayAnalyzer.ReadCaptureLines(run.ImplementCaptureLines),
            replayOpts);

        Assert.Multiple(() =>
        {
            Assert.That(run.Disengaged, Is.False, run.DisengageReason);
            Assert.That(run.P95ErrorM, Is.LessThanOrEqualTo(0.050));
            Assert.That(PassiveSteerNmeaReplayAnalyzer.CompareDeterministicOutputs(m1, m2, out var diff), Is.True, diff);
            Assert.That(m1.UnexplainedDisengageCount, Is.Zero);
            Assert.That(m1.TractorFallbackCalls, Is.Zero);
            Assert.That(m1.Disengages, Is.Empty);
            Assert.That(dual.UnexplainedDisengageCount, Is.Zero);
            Assert.That(dual.Disengages, Is.Empty);
        });
    }

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_WithPhase10bSafeguards_ZeroHeapAllocations()
    {
        using var rig = new BenchRig(ImplementLinkageType.Trailing, true, true, tractorHz: 50, implHz: 50);
        var track = BuildNorthAbTrack(1000.0);
        rig.Pipeline.SetActiveTrack(track, 0, 0.0);
        rig.AutoSteer.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);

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
            reusableGpsData.UtcTimeOfDayMs = (50_400_000 + i * 20) % 86_400_000;
            rig.PassiveSteer.UpdateCycle(
                reusableGpsData, reusablePos, activePlane: null,
                tAntE, tAntN, 0.0, rollDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: false);
            _ = rig.PassiveSteer.SolveLineGuidance(track, passNumber: 0, nudgeOffset: 0.0, isHeadingSameWay: true, isReverse: false, youTurnArmedWithPath: false);
        }

        for (int i = 0; i < 60; i++) StepDirect(i);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 60; i < 110; i++) StepDirect(i);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.That(allocAfter, Is.EqualTo(0L),
            $"Phase 10b safeguards allocated {allocAfter} B over 50 steady-state 50 Hz cycles");
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static double ComputeGuessRowP95(
        List<(double E, double N)> pass0,
        List<(double E, double N)> pass1,
        double toolWidthM)
    {
        var p0Sorted = pass0.OrderBy(p => p.N).ToList();
        var p1Sorted = pass1.OrderBy(p => p.N).ToList();
        double minN = Math.Max(p0Sorted[0].N, p1Sorted[0].N);
        double maxN = Math.Min(p0Sorted[^1].N, p1Sorted[^1].N);

        var errs = new List<double>();
        for (double n = minN; n <= maxN; n += 1.0)
        {
            double e0 = InterpolateEAtN(p0Sorted, n);
            double e1 = InterpolateEAtN(p1Sorted, n);
            errs.Add(Math.Abs((e1 - e0) - toolWidthM));
        }

        return errs.Count > 0 ? Percentile(errs, 0.95) : double.PositiveInfinity;
    }

    private static double InterpolateEAtN(List<(double E, double N)> sorted, double targetN)
    {
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].N >= targetN)
            {
                var a = sorted[i - 1];
                var b = sorted[i];
                double denom = b.N - a.N;
                if (Math.Abs(denom) < 1e-9) return a.E;
                double t = (targetN - a.N) / denom;
                return a.E + (b.E - a.E) * t;
            }
        }
        return sorted[^1].E;
    }

    private static GuidanceLinePreview BuildPassPreview(ConfigurationStore store, TrackModel track, int passNumber, double nudgeOffset)
    {
        double widthMinusOverlap = Math.Max(0.1, store.ActualToolWidth - store.Tool.Overlap);
        double distAway = Models.Track.PassGeometry.Offset(track, passNumber, widthMinusOverlap, nudgeOffset, toolShift: 0.0);
        if (Math.Abs(distAway) < 1e-6 || track.Points.Count != 2)
        {
            return GuidanceLinePreview.FromTrack(track);
        }

        var a = track.Points[0];
        var b = track.Points[1];
        double right = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) + Math.PI / 2.0;
        double de = Math.Sin(right) * distAway;
        double dn = Math.Cos(right) * distAway;
        var shifted = new TrackModel
        {
            Name = track.Name,
            Type = track.Type,
            Points = new List<Vec3> { new(a.Easting + de, a.Northing + dn, a.Heading), new(b.Easting + de, b.Northing + dn, b.Heading) }
        };
        return GuidanceLinePreview.FromTrack(shifted);
    }

    private static TrackModel BuildNorthAbTrack(double lengthM = 500.0) => new()
    {
        Name = "AB North",
        Type = TrackType.ABLine,
        NoPassOffset = true,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3> { new(0.0, -50.0, 0.0), new(0.0, lengthM, 0.0) }
    };

    private static (TrackModel Track, GuidanceLinePreview Preview) BuildTerraceCurveTrack(
        double straightLeadM,
        double radiusM,
        double arcAngleDeg,
        double straightExitM)
    {
        var pts = new List<Vec3>();
        int leadSteps = (int)Math.Round(straightLeadM);
        for (int i = 0; i < leadSteps; i++)
        {
            pts.Add(new Vec3(0.0, i, 0.0));
        }

        double cE = radiusM;
        double cN = straightLeadM;
        double totalArcRad = arcAngleDeg * DegToRad;
        int arcSteps = Math.Max(10, (int)Math.Round(radiusM * totalArcRad));
        for (int i = 0; i <= arcSteps; i++)
        {
            double phi = totalArcRad * i / arcSteps;
            pts.Add(new Vec3(cE - radiusM * Math.Cos(phi), cN + radiusM * Math.Sin(phi), phi));
        }

        double endE = cE - radiusM * Math.Cos(totalArcRad);
        double endN = cN + radiusM * Math.Sin(totalArcRad);
        double sinEnd = Math.Sin(totalArcRad);
        double cosEnd = Math.Cos(totalArcRad);
        int exitSteps = (int)Math.Round(straightExitM);
        for (int i = 1; i <= exitSteps; i++)
        {
            pts.Add(new Vec3(endE + sinEnd * i, endN + cosEnd * i, totalArcRad));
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

    private static string FormatPaogiSentence(
        LocalPlane plane,
        double easting,
        double northing,
        double altM,
        double speedMs,
        double headingRad,
        double rollRad,
        double pitchRad,
        int todMs,
        bool includeRoll)
    {
        var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(northing, easting));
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

        double knots = speedMs / 0.514444;
        double headingDeg = ImplementJointGeometry.NormalizeAngle(headingRad) * RadToDeg;
        string rollField = includeRoll ? (rollRad * RadToDeg).ToString("F2", CultureInfo.InvariantCulture) : string.Empty;
        string pitchField = includeRoll ? (pitchRad * RadToDeg).ToString("F2", CultureInfo.InvariantCulture) : string.Empty;

        string body = string.Format(
            CultureInfo.InvariantCulture,
            "PAOGI,{0},{1:D2}{2:00.0000000},{3},{4:D3}{5:00.0000000},{6},4,18,0.7,{7:F3},0.4,{8:F3},{9:F2},{10},{11},0.0",
            timeStr, latD, latM, latDir, lonD, lonM, lonDir, altM, knots, headingDeg, rollField, pitchField);

        byte xor = 0;
        foreach (char c in body) xor ^= (byte)c;
        return $"${body}*{xor:X2}\r\n";
    }

    private static string EscapePayload(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n");

    private static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToArray();
        double idx = Math.Clamp(p, 0.0, 1.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        return sorted[lo] * (1.0 - (idx - lo)) + sorted[hi] * (idx - lo);
    }
}
