// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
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

[TestFixture]
[NonParallelizable]
public class Phase8aSupervisorAndReceiverTests
{
    private const double DegToRad = Math.PI / 180.0;
    private readonly List<string> _tempDirs = new();

    [TearDown]
    public void TearDown()
    {
        foreach (string dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        _tempDirs.Clear();
    }

    private string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static byte[] FormatNmea(string body)
    {
        byte cs = 0;
        for (int i = 0; i < body.Length; i++)
        {
            cs ^= (byte)body[i];
        }
        return Encoding.ASCII.GetBytes($"${body}*{cs:X2}\r\n");
    }

    private static string FormatNmeaTime(int index, double dtSec)
    {
        double totalSec = 12 * 3600 + index * dtSec;
        int hh = (int)(totalSec / 3600);
        int mm = (int)((totalSec - hh * 3600) / 60);
        double ss = totalSec - hh * 3600 - mm * 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hh:00}{mm:00}{ss:00.00}");
    }

    [Test]
    public void ImplementReceiver_ShouldInterceptUdpSource_RespectsEnableAndConfiguredPort()
    {
        var store = new ConfigurationStore();
        using var rx = new ImplementReceiverService(store);

        // Disabled while passive implement steering is off
        store.Tool.IsPassiveSteerEnabled = false;
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps2), Is.False);
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps1), Is.False);
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.ModulePort), Is.False);

        // Enabled on GPS2 (:2222)
        store.Tool.IsPassiveSteerEnabled = true;
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps2), Is.True);
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps1), Is.False);
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.ModulePort), Is.False);
        Assert.That(rx.ActivePort, Is.EqualTo(UdpCommunicationService.Gps2Port));

        // Switched to GPS1 (:2211)
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps1Port;
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps1), Is.True);
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps2), Is.False);
        Assert.That(rx.ActivePort, Is.EqualTo(UdpCommunicationService.Gps1Port));

        // Switched to Custom UDP port or Disabled -> UdpCommunicationService should not intercept shared ports
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.CustomUdpPort;
        store.Connections.ImplementReceiverPort = 2245;
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps2), Is.False);
        Assert.That(rx.ActivePort, Is.EqualTo(2245));

        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Disabled;
        Assert.That(rx.ShouldInterceptUdpSource(GpsSource.Gps2), Is.False);
        Assert.That(rx.ActivePort, Is.EqualTo(0));
    }

    [Test]
    public void ImplementReceiver_ParsesMultiRateFamilies_IsolatesTractorAhrsAndHandlesRingWraparound()
    {
        var store = new ConfigurationStore
        {
            Connections =
            {
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port
            },
            Ahrs =
            {
                RollZero = 6.5,
                IsRollInvert = true
            }
        };

        using var rx = new ImplementReceiverService(store);
        Span<ImplementGpsPacket> drainBuf = stackalloc ImplementGpsPacket[32];
        long cursor = 0;

        // 1) 10 Hz $PAOGI & $PANDA: verify 100 ms inter-fix dt and zero tractor AHRS contamination
        byte[] paogi0 = FormatNmea("PAOGI,120000.00,4807.0380,N,01131.0000,E,4,16,0.7,340.0,0.5,10.0,0.0,4.5,-1.0,0.2");
        byte[] panda1 = FormatNmea("PANDA,120000.10,4807.0385,N,01131.0000,E,4,16,0.7,340.0,0.5,10.0,0.0,45,-10,2");
        rx.ProcessGpsDatagram(paogi0, GpsSource.Gps2);
        rx.ProcessGpsDatagram(panda1, GpsSource.Gps2);

        int count = rx.DrainNewPackets(ref cursor, drainBuf);
        Assert.That(count, Is.EqualTo(2));
        Assert.That(drainBuf[1].UtcEpochMs - drainBuf[0].UtcEpochMs, Is.EqualTo(100));
        Assert.That(drainBuf[0].RollDeg, Is.EqualTo(4.5).Within(0.05));
        Assert.That(drainBuf[1].RollDeg, Is.EqualTo(4.5).Within(0.05));
        Assert.That(drainBuf[0].IsRtkFixed, Is.True);

        // 2) $KSXT at +100 ms (posQuality=3 -> FixQuality=4, headingQuality=3 -> RollValid=true)
        byte[] ksxt2 = FormatNmea("KSXT,20261212120000.20,11.5166667,48.1173000,340.0,0.0,4.5,0.0,18.0,-1.0,3,3,16,16,0,0,0,0,0,0,0.5,");
        rx.ProcessGpsDatagram(ksxt2, GpsSource.Gps2);
        count = rx.DrainNewPackets(ref cursor, drainBuf);
        Assert.That(count, Is.EqualTo(1));
        Assert.That(drainBuf[0].FixQuality, Is.EqualTo(4));
        Assert.That(drainBuf[0].RollValid, Is.True);
        Assert.That(drainBuf[0].RollDeg, Is.EqualTo(4.5).Within(0.05));

        // 3) Standard multi-sentence epoch (GGA+VTG+HPR) warm-up (3 epochs) + 4th epoch
        rx.Reset();
        cursor = 0;
        for (int e = 0; e < 5; e++)
        {
            string t = FormatNmeaTime(e, 0.10);
            rx.ProcessGpsDatagram(FormatNmea($"GNGGA,{t},4807.0380,N,01131.0000,E,4,20,0.6,340.0,M,0.0,M,0.5,0"), GpsSource.Gps2);
            rx.ProcessGpsDatagram(FormatNmea($"GNVTG,0.0,T,0.0,M,9.72,N,18.0,K,D"), GpsSource.Gps2);
            rx.ProcessGpsDatagram(FormatNmea($"GNHPR,{t},000.0000,004.5000,000.0000,4,20,0.00,0999"), GpsSource.Gps2);
        }
        count = rx.DrainNewPackets(ref cursor, drainBuf);
        Assert.That(count, Is.GreaterThanOrEqualTo(4));
        Assert.That(drainBuf[count - 1].FixQuality, Is.EqualTo(4));
        Assert.That(drainBuf[count - 1].RollValid, Is.True);
        Assert.That(drainBuf[count - 1].RollDeg, Is.EqualTo(4.5).Within(0.05));

        // 4) 50 Hz burst (> 32 ring capacity) retains latest 32 in strict chronological 20 ms steps
        rx.Reset();
        cursor = 0;
        for (int i = 0; i < 42; i++)
        {
            string t = FormatNmeaTime(i, 0.02);
            rx.ProcessGpsDatagram(
                FormatNmea($"PAOGI,{t},4807.0380,N,01131.0000,E,4,16,0.7,340.0,0.5,10.0,0.0,4.5,-1.0,0.2"),
                GpsSource.Gps2);
        }
        count = rx.DrainNewPackets(ref cursor, drainBuf);
        Assert.That(count, Is.EqualTo(32));
        Assert.That(drainBuf[0].Sequence, Is.EqualTo(11));
        Assert.That(drainBuf[^1].Sequence, Is.EqualTo(42));
        for (int i = 1; i < count; i++)
        {
            Assert.That(drainBuf[i].UtcEpochMs - drainBuf[i - 1].UtcEpochMs, Is.EqualTo(20));
        }

        // 5) Zero-alloc GpsSentenceMonitor.GetRateHz(now)
        var mon = new GpsSentenceMonitor(() => 50.0);
        long t0 = Stopwatch.GetTimestamp();
        long stepTicks = (long)(0.02 * Stopwatch.Frequency);
        for (int i = 0; i < 20; i++)
        {
            mon.Record(paogi0, NmeaParseResult.Accepted, t0 + i * stepTicks);
        }
        long queryTime = t0 + 20 * stepTicks;
        _ = mon.GetRateHz(queryTime); // JIT warmup
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        double rateHz = mon.GetRateHz(queryTime);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.That(rateHz, Is.InRange(48.0, 52.0));
        Assert.That(allocAfter, Is.EqualTo(0));
    }

    [Test]
    public void ImplementReceiver_CustomUdpPort_IngestsLiveDatagramAndClosesCleanly()
    {
        int freePort;
        using (var probe = new UdpClient(0))
        {
            freePort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        var store = new ConfigurationStore
        {
            Tool = { IsPassiveSteerEnabled = true },
            Connections =
            {
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.CustomUdpPort,
                ImplementReceiverPort = freePort
            }
        };

        using var rx = new ImplementReceiverService(store);
        rx.Start();

        byte[] msg = FormatNmea("PAOGI,120000.00,4807.0380,N,01131.0000,E,4,18,0.6,340.0,0.4,10.0,0.0,3.2,-0.5,0.1");
        using (var sender = new UdpClient())
        {
            sender.Send(msg, msg.Length, new IPEndPoint(IPAddress.Loopback, freePort));
        }

        ImplementGpsPacket pkt = default;
        bool received = SpinWait.SpinUntil(() => rx.TryGetLatestPacket(out pkt), TimeSpan.FromSeconds(2));
        Assert.That(received, Is.True, "Custom UDP port did not receive datagram within 2 s");
        Assert.That(rx.IsConnected, Is.True);
        Assert.That(rx.RemoteAddress, Is.Not.Null);
        Assert.That(pkt.FixQuality, Is.EqualTo(4));
        Assert.That(pkt.RollDeg, Is.EqualTo(3.2).Within(0.05));

        rx.Stop();
    }

    [Test]
    public void Supervisor_ProfileSwapReset_AndFieldOpenCloseTerrainPersistence()
    {
        string root = CreateTempDir("aow-phase8a-sup");
        string vehDir = Path.Combine(root, "Vehicles");
        string toolDir = Path.Combine(root, "Tools");
        string fieldDir = Path.Combine(root, "FieldTerrace");
        Directory.CreateDirectory(vehDir);
        Directory.CreateDirectory(toolDir);
        Directory.CreateDirectory(fieldDir);

        var store = new ConfigurationStore();
        ConfigureTrailingRig(store);
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings());
        var cfgService = new ConfigurationService(
            new TestVehicleProfileService(vehDir),
            new TestToolProfileService(toolDir),
            settings,
            store);

        // Save two tractors + one planter tool
        cfgService.SaveProfiles("TractorA", "Planter1");
        cfgService.SaveProfiles("TractorB", "Planter1");

        // Train TractorA + Planter1 pairing profile
        var chainCfg = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var learner = new RigSlipLearner(chainCfg);
        var phi = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.02, 5.0, 0.01);
        for (int i = 0; i < 12; i++)
        {
            learner.ImplementModel.Update(in phi, 0.14);
        }
        var trained = learner.SaveToProfile("TractorA", "Planter1");
        trained.TrustedSampleCount = 12;
        cfgService.PairingProfiles.Save(trained);

        // Load TractorA + Planter1 as active rig
        Assert.That(cfgService.LoadProfiles("TractorA", "Planter1"), Is.True);

        var fieldService = Substitute.For<IFieldService>();
        using var rx = new ImplementReceiverService(store);
        var autoSteer = new AutoSteerService(
            new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(),
            new GpsService(),
            store);

        using var supervisor = new PassiveImplementSteerService(
            store, cfgService, fieldService, rx, autoSteer, NullLogger<PassiveImplementSteerService>.Instance);

        var telA = supervisor.GetTelemetrySnapshot();
        Assert.That(telA.LearnedWindows, Is.EqualTo(12));
        Assert.That(telA.ImplementLearnedTrust, Is.GreaterThan(0.0));
        Assert.That(telA.ActivePairingKey, Does.Contain("TractorA"));

        // Swap to TractorB + Planter1 -> undriven pair starts from nominal physics
        Assert.That(cfgService.LoadProfiles("TractorB", "Planter1"), Is.True);
        var telB = supervisor.GetTelemetrySnapshot();
        Assert.That(telB.LearnedWindows, Is.EqualTo(0));
        Assert.That(telB.ImplementLearnedTrust, Is.EqualTo(0.0));
        Assert.That(telB.ActivePairingKey, Does.Contain("TractorB"));

        // Swap back to TractorA + Planter1 -> learned state restores
        Assert.That(cfgService.LoadProfiles("TractorA", "Planter1"), Is.True);
        Assert.That(supervisor.GetTelemetrySnapshot().LearnedWindows, Is.EqualTo(12));

        // ResetLearnedModel -> clears trust and deletes pairing file
        supervisor.ResetLearnedModel();
        var telReset = supervisor.GetTelemetrySnapshot();
        Assert.That(telReset.LearnedWindows, Is.EqualTo(0));
        Assert.That(telReset.ImplementLearnedTrust, Is.EqualTo(0.0));
        Assert.That(cfgService.PairingProfiles.Exists("TractorA", "Planter1"), Is.False);

        // Field open -> loads FieldTerrainGrid from elevation.csv; field close -> clears it
        var csv = new StringBuilder();
        csv.AppendLine("latitude,longitude,elevation,fixQuality,easting,northing,heading,roll,pitch");
        for (int e = -10; e <= 30; e += 5)
        {
            for (int n = -10; n <= 60; n += 5)
            {
                double elev = 100.0 + e * Math.Tan(8.0 * DegToRad);
                csv.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"41.2000000,-95.1000000,{elev:F3},4,{e:F3},{n:F3},0.000,8.000,0.000"));
            }
        }
        File.WriteAllText(Path.Combine(fieldDir, "elevation.csv"), csv.ToString());

        var field = new Field
        {
            Name = "Terrace1",
            DirectoryPath = fieldDir,
            Origin = new Position { Latitude = 41.2, Longitude = -95.1 }
        };
        fieldService.ActiveFieldChanged += Raise.Event<EventHandler<Field?>>(fieldService, field);
        Assert.That(supervisor.GetTelemetrySnapshot().TerrainCoveredCells, Is.GreaterThan(0));

        fieldService.ActiveFieldChanged += Raise.Event<EventHandler<Field?>>(fieldService, (Field?)null);
        Assert.That(supervisor.GetTelemetrySnapshot().TerrainCoveredCells, Is.EqualTo(0));
    }

    [Test]
    public void Supervisor_BorrowedRollOnJointedImplement_WarnsOperatorExplicitly()
    {
        var store = new ConfigurationStore();
        ConfigureTrailingRig(store);
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;

        var cfgService = CreateInMemoryConfigService(store);
        var fieldService = Substitute.For<IFieldService>();
        using var rx = new ImplementReceiverService(store);
        var autoSteer = new AutoSteerService(
            new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(),
            new GpsService(),
            store);
        using var supervisor = new PassiveImplementSteerService(
            store, cfgService, fieldService, rx, autoSteer, NullLogger<PassiveImplementSteerService>.Instance);

        var chainCfg = supervisor.ChainConfig;
        var plane = new LocalPlane(new Wgs84(41.2, -95.1), new SharedFieldProperties());
        var track = NorthAbLine();
        double rollDeg = 8.0;
        double rollRad = rollDeg * DegToRad;

        bool sawBorrowedRollWarning = false;
        PassiveImplementGuidanceOutcome lastOutcome = default;
        long baseEpochMs = 1_700_000_000_000L;
        for (int i = 0; i < 8; i++)
        {
            long epoch = baseEpochMs + i * 100L;
            double axleN = 10.0 + i * 0.5;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(chainCfg, 0.0, axleN, 0.0, rollRad);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(
                chainCfg, 0.0, axleN - chainCfg.TractorHitchLength - chainCfg.ImplementHitchLength, 0.0, rollRad);

            rx.PushSimulatedFix(new SimulatedReceiverFix(
                UtcEpochMs: epoch,
                Easting: iAntE,
                Northing: iAntN,
                AltitudeM: 300.0,
                GroundElevationM: 298.0,
                HeadingRad: 0.0,
                RollRad: 0.0,
                PitchRad: 0.0,
                SpeedMs: 5.0,
                IsRtkFixed: true,
                RollSource: ImplementRollSource.None));

            var tractorData = MakeTractorGpsData(plane, tAntE, tAntN, speedMs: 5.0, headingDeg: 0.0, rollDeg: rollDeg, rollValid: true, fixQuality: 4, epochMs: epoch);
            supervisor.UpdateCycle(
                tractorData, tractorData.CurrentPosition, plane,
                tAntE, tAntN, 0.0, rollDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true);
            lastOutcome = supervisor.SolveLineGuidance(track, passNumber: 0, nudgeOffset: 0.0, isHeadingSameWay: true, isReverse: false, youTurnArmedWithPath: false);
            if (lastOutcome.StatusMessage == PassiveImplementSteerService.BorrowedRollWarningMessage)
            {
                sawBorrowedRollWarning = true;
            }
        }

        Assert.That(lastOutcome.HasGuidance, Is.True);
        Assert.That(lastOutcome.ShouldDisengage, Is.False);
        Assert.That(sawBorrowedRollWarning, Is.True);
        Assert.That(supervisor.GetTelemetrySnapshot().BorrowedRollWarningActive, Is.True);
    }

    [Test]
    public void RealGpsPipeline_MountedWithoutReceiverSteers_JointedSafetyStopsDisengageWithZeroFallback()
    {
        var harness = CreatePipelineHarness();
        using var rx = harness.ImplementReceiver;
        using var supervisor = harness.Supervisor;

        // 1) RearMounted with ImplementReceiverSource = Disabled -> allowed and steers via MPC
        harness.Store.Tool.SetToolType("rear");
        harness.Store.Tool.IsPassiveSteerEnabled = true;
        harness.Store.Tool.Width = 6.0;
        harness.Store.Tool.WorkingPointFromHitch = 0.3;
        harness.Store.Vehicle.ThreePointHitchLength = 1.2;
        harness.Store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Disabled;

        var track = NorthAbLine();
        harness.Pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.0);
        harness.Pipeline.SetAutoSteerEngaged(true);

        long epoch = 1_700_000_000_000L;
        GpsCycleResult mountedRes = null!;
        for (int i = 0; i < 4; i++)
        {
            epoch += 100L;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(
                supervisor.ChainConfig, 0.4, 10.0 + i * 0.5, 0.0, 0.0);
            mountedRes = harness.StepTractor(tAntE, tAntN, speedMs: 5.0, headingDeg: 0.0, rollDeg: 0.0, rollValid: true, fixQuality: 4, epochMs: epoch);
        }

        Assert.That(mountedRes.IsAutoSteerEngaged, Is.True);
        Assert.That(mountedRes.AutoSteerDisengagedThisCycle, Is.False);
        Assert.That(mountedRes.Guidance, Is.Not.Null);
        Assert.That(mountedRes.Guidance!.HasGuidance, Is.True);
        Assert.That(mountedRes.Guidance.SteerAngle, Is.Not.EqualTo(0.0));

        // 2) Trailing with ImplementReceiverSource = Disabled -> immediate safety disengage, ZERO Pure Pursuit fallback
        ConfigureTrailingRig(harness.Store);
        harness.Store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Disabled;
        harness.Pipeline.SetAutoSteerEngaged(true);
        epoch += 100L;
        var missingRxRes = harness.StepTractor(1.0, 20.0, speedMs: 5.0, headingDeg: 0.0, rollDeg: 0.0, rollValid: true, fixQuality: 4, epochMs: epoch);

        Assert.That(missingRxRes.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(missingRxRes.IsAutoSteerEngaged, Is.False);
        Assert.That(missingRxRes.DisengageReason, Is.EqualTo(PassiveImplementSteerService.MissingImplementReceiverReason));
        Assert.That(missingRxRes.Guidance!.HasGuidance, Is.False);
        Assert.That(missingRxRes.Guidance.SteerAngle, Is.EqualTo(0.0));

        // 3) Trailing with active GPS2 receiver: seed estimator in free-drive, then engage + safety stops
        harness.Store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
        harness.Pipeline.SetAutoSteerEngaged(false);

        double nPos = 25.0;
        for (int i = 0; i < 3; i++)
        {
            epoch += 100L;
            nPos += 0.5;
            harness.StepTrailingSynced(axleE: 0.3, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        }

        harness.Pipeline.SetAutoSteerEngaged(true);
        GpsCycleResult healthyRes = null!;
        for (int i = 0; i < 3; i++)
        {
            epoch += 100L;
            nPos += 0.5;
            healthyRes = harness.StepTrailingSynced(axleE: 0.3, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        }
        Assert.That(healthyRes.IsAutoSteerEngaged, Is.True);
        Assert.That(healthyRes.Guidance!.HasGuidance, Is.True);
        Assert.That(harness.ToolPosition.IsToolPositionReady, Is.True);

        // 3a) Implement GPS fix dropout > 0.30 s -> LostImplementFixReason, zero fallback
        epoch += 400L;
        nPos += 2.0;
        var (lostAntE, lostAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(supervisor.ChainConfig, 0.3, nPos, 0.0, 4.0 * DegToRad);
        var lostImplRes = harness.StepTractor(lostAntE, lostAntN, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, rollValid: true, fixQuality: 4, epochMs: epoch);
        Assert.That(lostImplRes.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(lostImplRes.IsAutoSteerEngaged, Is.False);
        Assert.That(lostImplRes.DisengageReason, Is.EqualTo(PassiveImplementSteerService.LostImplementFixReason));
        Assert.That(lostImplRes.Guidance!.HasGuidance, Is.False);

        // Re-sync in free-drive & re-engage
        for (int i = 0; i < 3; i++)
        {
            epoch += 100L;
            nPos += 0.5;
            harness.StepTrailingSynced(axleE: 0.2, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        }
        harness.Pipeline.SetAutoSteerEngaged(true);
        epoch += 100L;
        nPos += 0.5;
        healthyRes = harness.StepTrailingSynced(axleE: 0.2, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        Assert.That(healthyRes.IsAutoSteerEngaged, Is.True);

        // 3b) Missing tractor RTK (FixQuality = 5 float) -> MissingTractorRtkReason
        epoch += 100L;
        nPos += 0.5;
        harness.PushTrailingImplementFix(axleE: 0.2, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        var (rtkAntE, rtkAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(supervisor.ChainConfig, 0.2, nPos, 0.0, 4.0 * DegToRad);
        var lostRtkRes = harness.StepTractor(rtkAntE, rtkAntN, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, rollValid: true, fixQuality: 5, epochMs: epoch);
        Assert.That(lostRtkRes.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(lostRtkRes.IsAutoSteerEngaged, Is.False);
        Assert.That(lostRtkRes.DisengageReason, Is.EqualTo(PassiveImplementSteerService.MissingTractorRtkReason));
        Assert.That(lostRtkRes.Guidance!.HasGuidance, Is.False);

        // Re-sync in free-drive & re-engage
        for (int i = 0; i < 3; i++)
        {
            epoch += 100L;
            nPos += 0.5;
            harness.StepTrailingSynced(axleE: 0.2, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        }
        harness.Pipeline.SetAutoSteerEngaged(true);
        epoch += 100L;
        nPos += 0.5;
        healthyRes = harness.StepTrailingSynced(axleE: 0.2, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        Assert.That(healthyRes.IsAutoSteerEngaged, Is.True);

        // 3c) Lost tractor roll correction -> LostTractorRollReason
        epoch += 100L;
        nPos += 0.5;
        harness.PushTrailingImplementFix(axleE: 0.2, axleN: nPos, speedMs: 5.0, headingDeg: 0.0, rollDeg: 4.0, epochMs: epoch);
        var (rollAntE, rollAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(supervisor.ChainConfig, 0.2, nPos, 0.0, 4.0 * DegToRad);
        var lostRollRes = harness.StepTractor(rollAntE, rollAntN, speedMs: 5.0, headingDeg: 0.0, rollDeg: 0.0, rollValid: false, fixQuality: 4, epochMs: epoch);
        Assert.That(lostRollRes.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(lostRollRes.IsAutoSteerEngaged, Is.False);
        Assert.That(lostRollRes.DisengageReason, Is.EqualTo(PassiveImplementSteerService.LostTractorRollReason));
        Assert.That(lostRollRes.Guidance!.HasGuidance, Is.False);

        harness.Pipeline.Stop();
        harness.GpsService.Stop();
    }

    [Test]
    public void SteadyState50HzHotPath_AllocatesZeroHeapBytesPerFix()
    {
        var store = new ConfigurationStore();
        ConfigureTrailingRig(store);
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;

        var cfgService = CreateInMemoryConfigService(store);
        var fieldService = Substitute.For<IFieldService>();
        using var rx = new ImplementReceiverService(store);
        var autoSteer = new AutoSteerService(
            new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(),
            new GpsService(),
            store);
        using var supervisor = new PassiveImplementSteerService(
            store, cfgService, fieldService, rx, autoSteer, NullLogger<PassiveImplementSteerService>.Instance);

        var chainCfg = supervisor.ChainConfig;
        var plane = new LocalPlane(new Wgs84(41.2, -95.1), new SharedFieldProperties());
        var track = NorthAbLine();
        double rollDeg = 6.0;
        double rollRad = rollDeg * DegToRad;

        var reusablePos = new Position { Latitude = 41.2, Longitude = -95.1, Altitude = 300.0, Heading = 0.0, Speed = 5.0 };
        var reusableGps = new GpsData
        {
            CurrentPosition = reusablePos,
            FixQuality = 4,
            IsValid = true,
            RollValid = true,
            ImuValid = true,
            ImuRoll = rollDeg,
            ImuPitch = 0.0,
            ImuYawRate = 0.0,
            HasDualHeading = true,
            SentenceType = GpsSentenceType.Paogi
        };

        long epochMs = 1_700_000_000_000L;
        double axleN = 5.0;

        // Warm up caches, RigSlipLearner windows & Tier-1 JIT (60 cycles at 50 Hz)
        for (int i = 0; i < 60; i++)
        {
            epochMs += 20L;
            axleN += 0.10;
            bool ok = StepHotPathOnce(rx, supervisor, chainCfg, plane, track, reusableGps, reusablePos, axleN, rollDeg, rollRad, epochMs);
            if (i >= 2) Assert.That(ok, Is.True);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Measure 50 consecutive steady-state 50 Hz cycles without NUnit Assert allocations inside the loop
        bool allValid = true;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            epochMs += 20L;
            axleN += 0.10;
            allValid &= StepHotPathOnce(rx, supervisor, chainCfg, plane, track, reusableGps, reusablePos, axleN, rollDeg, rollRad, epochMs);
        }
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.That(allValid, Is.True);
        Assert.That(allocatedBytes, Is.EqualTo(0),
            "Steady-state passive implement steer hot path must allocate 0 heap bytes per fix");
    }

    private static bool StepHotPathOnce(
        ImplementReceiverService rx,
        PassiveImplementSteerService supervisor,
        KinematicChainConfig chainCfg,
        LocalPlane plane,
        TrackModel track,
        GpsData reusableGps,
        Position reusablePos,
        double axleN,
        double rollDeg,
        double rollRad,
        long epochMs)
    {
        var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(chainCfg, 3.05, axleN, 0.0, rollRad);
        var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(
            chainCfg, 3.05, axleN - chainCfg.TractorHitchLength - chainCfg.ImplementHitchLength, 0.0, rollRad);

        rx.PushSimulatedFix(new SimulatedReceiverFix(
            UtcEpochMs: epochMs,
            Easting: iAntE,
            Northing: iAntN,
            AltitudeM: 300.0,
            GroundElevationM: 298.0,
            HeadingRad: 0.0,
            RollRad: rollRad,
            PitchRad: 0.0,
            SpeedMs: 5.0,
            IsRtkFixed: true,
            RollSource: ImplementRollSource.Sensor));

        reusableGps.UtcEpochMs = epochMs;
        supervisor.UpdateCycle(
            reusableGps,
            reusablePos,
            plane,
            tAntE,
            tAntN,
            0.0,
            rollDeg,
            0.0,
            0.0,
            isReverse: false,
            autoSteerEngaged: true);

        var outcome = supervisor.SolveLineGuidance(
            track,
            passNumber: 0,
            nudgeOffset: 0.0,
            isHeadingSameWay: true,
            isReverse: false,
            youTurnArmedWithPath: false);

        var tel = supervisor.GetTelemetrySnapshot();
        return outcome.HasGuidance && tel.EstimatorValid;
    }

    private static void ConfigureTrailingRig(ConfigurationStore store)
    {
        store.Tool.SetToolType("trailing");
        store.Tool.IsPassiveSteerEnabled = true;
        store.Tool.Width = 6.0;
        store.Tool.Overlap = 0.0;
        store.Tool.Offset = 0.0;
        store.Tool.TrailingHitchLength = 4.0;
        store.Tool.TrailingToolToPivotLength = 0.5;
        store.Tool.ImplementAntennaHeight = 2.0;
        store.Tool.ImplementAntennaBehindAxle = 0.0;
        store.Tool.ImplementAntennaOffset = 0.0;
        store.Tool.MaxWorkingPointErrorM = 3.0;
        store.Tool.MaxArticulationAngleDeg = 55.0;

        store.Vehicle.Wheelbase = 2.8;
        store.Vehicle.HitchLength = 1.5;
        store.Vehicle.AntennaHeight = 2.5;
        store.Vehicle.AntennaPivot = 0.0;
        store.Vehicle.AntennaOffset = 0.0;
        store.Vehicle.MaxSteerAngle = 35.0;

        store.NumSections = 1;
        store.Tool.SetSectionWidth(0, 600);
    }

    private static TrackModel NorthAbLine() => new()
    {
        Name = "AB-North",
        Type = AgOpenWeb.Models.Track.TrackType.ABLine,
        Points = new List<Vec3> { new(0, -100, 0), new(0, 500, 0) }
    };

    private IConfigurationService CreateInMemoryConfigService(ConfigurationStore store)
    {
        string pairingsDir = CreateTempDir("aow-pairings-mem");
        var pairingSvc = new ImplementPairingProfileService(pairingsDir);
        var cfg = Substitute.For<IConfigurationService>();
        cfg.Store.Returns(store);
        cfg.PairingsDirectory.Returns(pairingsDir);
        cfg.PairingProfiles.Returns(pairingSvc);
        return cfg;
    }

    private static GpsData MakeTractorGpsData(
        LocalPlane plane,
        double antE,
        double antN,
        double speedMs,
        double headingDeg,
        double rollDeg,
        bool rollValid,
        int fixQuality,
        long epochMs)
    {
        var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(antN, antE));
        return new GpsData
        {
            CurrentPosition = new Position
            {
                Latitude = wgs.Latitude,
                Longitude = wgs.Longitude,
                Altitude = 300.0,
                Heading = headingDeg,
                Speed = speedMs
            },
            FixQuality = fixQuality,
            IsValid = fixQuality > 0,
            RollValid = rollValid,
            ImuValid = rollValid,
            ImuRoll = rollDeg,
            ImuPitch = 0.0,
            ImuYawRate = 0.0,
            HasDualHeading = true,
            SentenceType = GpsSentenceType.Paogi,
            UtcEpochMs = epochMs
        };
    }

    private PipelineHarness CreatePipelineHarness()
    {
        var store = new ConfigurationStore();
        var cfgService = CreateInMemoryConfigService(store);
        var fieldService = Substitute.For<IFieldService>();
        var gpsService = new GpsService();
        gpsService.Start();

        var toolPosition = new ToolPositionService(store);
        var coverage = new CoverageMapService(store);
        var sectionControl = new SectionControlService(toolPosition, coverage, store);
        var udp = Substitute.For<IUdpCommunicationService>();
        var autoSteer = new AutoSteerService(new TrackGuidanceService(), udp, gpsService, store);
        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));

        var implRx = new ImplementReceiverService(store);
        var supervisor = new PassiveImplementSteerService(
            store, cfgService, fieldService, implRx, autoSteer, NullLogger<PassiveImplementSteerService>.Instance);

        var posEstimator = new PositionEstimator();
        var controlTick = new ControlTick(toolPosition, sectionControl, autoSteer, posEstimator, store, supervisor);
        var pipeline = new GpsPipelineService(
            gpsService,
            toolPosition,
            new TrackGuidanceService(),
            sectionControl,
            coverage,
            autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new Geometry.PolygonOffsetService(), store),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, store),
                NullLogger<YouTurnStateMachine>.Instance,
                store),
            Substitute.For<IAudioService>(),
            new PipelineIntents(),
            headingFusion,
            NullLogger<GpsPipelineService>.Instance,
            store,
            posEstimator,
            turnPlanner: null,
            passiveImplementSteerService: supervisor);

        pipeline.PoseEstimatorUpdated += ts => controlTick.Run(ts);

        var plane = new LocalPlane(new Wgs84(41.2, -95.1), new SharedFieldProperties());
        pipeline.SetLocalPlane(plane);
        pipeline.SetSimulatorEnabled(true);
        pipeline.SynchronousMode = true;
        pipeline.Start();

        return new PipelineHarness(store, plane, gpsService, toolPosition, implRx, supervisor, pipeline);
    }

    private sealed class PipelineHarness
    {
        private GpsCycleResult? _lastResult;

        public PipelineHarness(
            ConfigurationStore store,
            LocalPlane plane,
            GpsService gpsService,
            ToolPositionService toolPosition,
            ImplementReceiverService implementReceiver,
            PassiveImplementSteerService supervisor,
            GpsPipelineService pipeline)
        {
            Store = store;
            Plane = plane;
            GpsService = gpsService;
            ToolPosition = toolPosition;
            ImplementReceiver = implementReceiver;
            Supervisor = supervisor;
            Pipeline = pipeline;
            Pipeline.CycleCompleted += r => _lastResult = r;
        }

        public ConfigurationStore Store { get; }
        public LocalPlane Plane { get; }
        public GpsService GpsService { get; }
        public ToolPositionService ToolPosition { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService Supervisor { get; }
        public GpsPipelineService Pipeline { get; }

        public GpsCycleResult StepTractor(
            double antE,
            double antN,
            double speedMs,
            double headingDeg,
            double rollDeg,
            bool rollValid,
            int fixQuality,
            long epochMs)
        {
            _lastResult = null;
            var data = MakeTractorGpsData(Plane, antE, antN, speedMs, headingDeg, rollDeg, rollValid, fixQuality, epochMs);
            GpsService.UpdateGpsData(data);
            return _lastResult!;
        }

        public void PushTrailingImplementFix(
            double axleE,
            double axleN,
            double speedMs,
            double headingDeg,
            double rollDeg,
            long epochMs)
        {
            var cfg = Supervisor.ChainConfig;
            double headingRad = headingDeg * DegToRad;
            double rollRad = rollDeg * DegToRad;
            double implAxleE = axleE - Math.Sin(headingRad) * (cfg.TractorHitchLength + cfg.ImplementHitchLength);
            double implAxleN = axleN - Math.Cos(headingRad) * (cfg.TractorHitchLength + cfg.ImplementHitchLength);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, implAxleE, implAxleN, headingRad, rollRad);

            ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                UtcEpochMs: epochMs,
                Easting: iAntE,
                Northing: iAntN,
                AltitudeM: 300.0,
                GroundElevationM: 298.0,
                HeadingRad: headingRad,
                RollRad: rollRad,
                PitchRad: 0.0,
                SpeedMs: speedMs,
                IsRtkFixed: true,
                RollSource: ImplementRollSource.Sensor));
        }

        public GpsCycleResult StepTrailingSynced(
            double axleE,
            double axleN,
            double speedMs,
            double headingDeg,
            double rollDeg,
            long epochMs)
        {
            var cfg = Supervisor.ChainConfig;
            double headingRad = headingDeg * DegToRad;
            double rollRad = rollDeg * DegToRad;
            PushTrailingImplementFix(axleE, axleN, speedMs, headingDeg, rollDeg, epochMs);
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, axleE, axleN, headingRad, rollRad);
            return StepTractor(tAntE, tAntN, speedMs, headingDeg, rollDeg, rollValid: true, fixQuality: 4, epochMs: epochMs);
        }
    }

    [Test]
    public void SimulatorMode_TrailingWithDisabledReceiver_SynthesizesRtkImplementFix()
    {
        var store = new ConfigurationStore();
        ConfigureTrailingRig(store);
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Disabled;

        using var rx = new ImplementReceiverService(store);
        var autoSteer = Substitute.For<IAutoSteerService>();
        var fieldService = Substitute.For<IFieldService>();
        using var supervisor = new PassiveImplementSteerService(
            store,
            CreateInMemoryConfigService(store),
            fieldService,
            rx,
            autoSteer);

        supervisor.SetTerrainSurface(new UniformSlopeSurface(slopeAngleDeg: 5.0, fallDirectionDeg: 90.0));

        var plane = new LocalPlane(new Wgs84(40.0, -95.0), new SharedFieldProperties());
        long baseEpoch = 1_750_000_000_000L;
        for (int i = 0; i < 6; i++)
        {
            long epochMs = baseEpoch + i * 100L;
            double northing = i * 0.3;
            var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(northing, 0.0));
            var pos = new Position
            {
                Latitude = wgs.Latitude,
                Longitude = wgs.Longitude,
                Altitude = 300.0,
                Easting = 0.0,
                Northing = northing,
                Heading = 0.0,
                Speed = 3.0
            };
            var simData = new GpsData
            {
                CurrentPosition = pos,
                FixQuality = 4,
                SatellitesInUse = 12,
                Hdop = 0.7,
                HasDualHeading = true,
                ImuHeading = 0.0,
                ImuRoll = 5.0,
                ImuValid = true,
                SentenceType = GpsSentenceType.Simulator,
                UtcEpochMs = epochMs,
                Timestamp = DateTime.UtcNow
            };

            supervisor.UpdateCycle(
                simData,
                pos,
                plane,
                antennaE: 0.0,
                antennaN: northing,
                headingRad: 0.0,
                filteredTractorRollDeg: 5.0,
                driftE: 0.0,
                driftN: 0.0,
                isReverse: false,
                autoSteerEngaged: true,
                isInYouTurn: false);
        }

        var telemetry = supervisor.GetTelemetrySnapshot();
        Assert.That(telemetry.ReceiverConnected, Is.True);
        Assert.That(telemetry.ImplementFixQuality, Is.EqualTo(4));
        Assert.That(telemetry.EstimatorValid, Is.True);
        Assert.That(telemetry.LastDisengageReason, Is.Empty);

        var snap = supervisor.CurrentEstimatorSnapshot;
        Assert.That(snap.IsValid, Is.True);
        Assert.That(snap.TongueLengthResidualM, Is.LessThan(0.05));
    }

    [Test]
    public void SimulatorMode_ClosedLoopABLine_AcquiresAndTracksSmoothly()
    {
        var store = new ConfigurationStore();
        ConfigureTrailingRig(store);
        store.Vehicle.Wheelbase = 3.0;
        store.Vehicle.AntennaPivot = 1.2;
        store.Vehicle.AntennaHeight = 3.0;
        store.Vehicle.HitchLength = 1.1;
        store.Tool.TrailingHitchLength = 4.0;
        store.Tool.TrailingToolToPivotLength = 0.5;
        store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Disabled;

        using var rx = new ImplementReceiverService(store);
        var autoSteer = Substitute.For<IAutoSteerService>();
        var fieldService = Substitute.For<IFieldService>();
        using var supervisor = new PassiveImplementSteerService(
            store,
            CreateInMemoryConfigService(store),
            fieldService,
            rx,
            autoSteer);

        var plane = new LocalPlane(new Wgs84(45.0, -93.0), new SharedFieldProperties());
        var track = new TrackModel
        {
            Name = "AB-North",
            Type = AgOpenWeb.Models.Track.TrackType.ABLine,
            Points = new List<Vec3> { new(0, -50, 0), new(0, 500, 0) }
        };

        var sim = new GpsSimulationService
        {
            WheelbaseMeters = 3.0
        };
        var startWgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(0.0, 3.0));
        sim.Initialize(startWgs);
        sim.SetHeading(0.0);
        sim.StepDistance = 10.0 / 40.0; // 10 km/h

        SimulatedGpsData? lastSimData = null;
        sim.GpsDataUpdated += (_, e) => lastSimData = e.Data;

        const double dt = 1.0 / 30.0;
        long baseEpoch = 1_750_000_000_000L;
        double steerCmd = 0.0;
        double prevSteerCmd = 0.0;
        double maxLateSteerJumpDeg = 0.0;
        PassiveImplementGuidanceOutcome outcome = default;

        for (int i = 0; i < 300; i++)
        {
            sim.Tick(steerCmd, dt);
            Assert.That(lastSimData, Is.Not.Null);

            var local = plane.ConvertWgs84ToGeoCoord(lastSimData!.Position);
            double headingRad = lastSimData.HeadingDegrees * DegToRad;
            double antE = local.Easting + Math.Sin(headingRad) * store.Vehicle.AntennaPivot;
            double antN = local.Northing + Math.Cos(headingRad) * store.Vehicle.AntennaPivot;
            long epochMs = baseEpoch + (long)Math.Round(i * dt * 1000.0);

            var pos = new Position
            {
                Latitude = lastSimData.Position.Latitude,
                Longitude = lastSimData.Position.Longitude,
                Altitude = lastSimData.Altitude,
                Easting = antE,
                Northing = antN,
                Heading = lastSimData.HeadingDegrees,
                Speed = lastSimData.SpeedKmh / 3.6
            };
            var gpsData = new GpsData
            {
                CurrentPosition = pos,
                FixQuality = 4,
                SatellitesInUse = 12,
                Hdop = 0.7,
                HasDualHeading = true,
                ImuHeading = lastSimData.HeadingDegrees,
                ImuRoll = 0.0,
                ImuPitch = 0.0,
                ImuYawRate = lastSimData.YawRateDegS,
                ImuValid = true,
                SentenceType = GpsSentenceType.Simulator,
                UtcEpochMs = epochMs,
                Timestamp = DateTime.UtcNow
            };

            supervisor.UpdateCycle(
                gpsData,
                pos,
                plane,
                antennaE: antE,
                antennaN: antN,
                headingRad: headingRad,
                filteredTractorRollDeg: 0.0,
                driftE: 0.0,
                driftN: 0.0,
                isReverse: false,
                autoSteerEngaged: true,
                isInYouTurn: false);

            outcome = supervisor.SolveLineGuidance(
                track,
                passNumber: 0,
                nudgeOffset: 0.0,
                isHeadingSameWay: true,
                isReverse: false,
                youTurnArmedWithPath: false);

            Assert.That(outcome.ShouldDisengage, Is.False, $"Disengaged at step {i}: {outcome.DisengageReason}");
            Assert.That(outcome.HasGuidance, Is.True, $"Lost guidance at step {i}");

            if (i >= 270)
            {
                double jump = Math.Abs(outcome.SteerAngleDeg - prevSteerCmd);
                if (jump > maxLateSteerJumpDeg)
                {
                    maxLateSteerJumpDeg = jump;
                }
            }

            prevSteerCmd = outcome.SteerAngleDeg;
            steerCmd = outcome.SteerAngleDeg;
        }

        double eta = supervisor.CurrentEstimatorSnapshot.SteeringEfficiencyEta;
        Assert.That(eta, Is.InRange(0.85, 1.15), $"SteeringEfficiencyEta drifted to {eta:F3}");
        Assert.That(Math.Abs(outcome.WorkingPointCrossTrackM), Is.LessThan(0.25),
            $"Working point XTE={outcome.WorkingPointCrossTrackM:F3} m");
        Assert.That(maxLateSteerJumpDeg, Is.LessThan(5.0),
            $"Max steer jump in last 30 ticks was {maxLateSteerJumpDeg:F2} deg");
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir)
            : base(NullLogger<VehicleProfileService>.Instance, dir)
        {
        }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir)
        {
        }
    }
}
