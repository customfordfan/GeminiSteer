// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Verifies binary wire parity between <see cref="WireCodec"/> (C# host encoder) and
/// <c>wwwroot/transport.js</c> (browser binary decoder) for Phase 8 Passive Implement Steering
/// configuration and live telemetry frames.
/// </summary>
[TestFixture]
public class ImplementSteerWireTests
{
    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln")))
        {
            dir = dir.Parent;
        }
        Assert.That(dir, Is.Not.Null, "Could not locate AgOpenWeb.sln");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }

    [Test]
    public void WireCodec_ConfigAndStatusFramesWithImplementSteer_DecodeIdenticallyInTransportJs()
    {
        var cfg = new ConfigDto(
            new VehicleConfigDto("Tractor8R", 0, 1, 1.1, 1.15, 2.4, 2.9, 1.9, 1.0, 3.1, 0.0, 0.0, 0.0, 0.0),
            new GpsConfigDto(true, 0.0, 0.25, false, 1.2, 0.05, 0.5, 0.3, true, true, 1, 20),
            new RollConfigDto(0.0, 0.1, false),
            new ToolConfigDto(
                Type: 3, HitchType: 1, WorkingPointFromHitch: 0.0, TrailingHitchLength: 3.6,
                TankTrailingHitchLength: 2.8, Length: 4.5,
                LookAheadOn: 1.0, LookAheadOff: 0.5, TurnOffDelay: 0.0,
                Offset: 0.25, Overlap: 0.05, TrailingToolToPivotLength: 0.5,
                IsSectionsNotZones: true, NumSections: 4, DefaultSectionWidth: 200.0,
                SectionWidths: new[] { 200.0, 200.0, 200.0, 200.0 },
                Zones: 2, ZoneRanges: new[] { 0, 2, 4, 0, 0, 0, 0, 0, 0 },
                IsMultiColoredSections: false, SectionColors: new[] { 0x00FF00, 0x00FF00, 0x00FF00, 0x00FF00 },
                SingleCoverageColor: 0x98FB98,
                IsSectionOffWhenOut: true, IsHeadlandSectionControl: true, MinCoverage: 100,
                SlowSpeedCutoff: 0.5, CoverageMargin: 5.0,
                IsWorkSwitchEnabled: false, IsWorkSwitchActiveLow: false, IsWorkSwitchManualSections: false,
                IsSteerSwitchEnabled: false, IsSteerSwitchManualSections: false, TotalWidth: 8.0,
                IsPassiveSteerEnabled: true,
                ImplementAntennaHeight: 2.15,
                ImplementAntennaBehindAxle: -0.35,
                ImplementAntennaOffset: 0.12,
                TankRearHitchLength: 1.05,
                MaxWorkingPointErrorM: 1.35,
                MaxArticulationAngleDeg: 52.0,
                ImplementReceiverSource: 3,
                ImplementReceiverPort: 2228),
            new UturnConfigDto(0, 12.0, 14, 7.5, 2.0, 80.0),
            new TramConfigDto(3, false, 1, 24.0, false),
            new MachineConfigDto(true, 4, 1.0, 3, false, 0, 0, 0, 0, new int[24]),
            new DisplayConfigDto(true, true, true, false, true, true, true, true, false, 6, "Ultra", true, true, true, true, true, true, false, false, false, 1.0, true, 100, true),
            new AutoSteerConfigDto(
                3.0, 0.1, false, 1.0, 1.0,
                0, 110.0, 100, 38,
                0.2, 5, 1.5, 0.9,
                40, 220, 25,
                false, false, false, 10, 50, 50,
                false, false, false, false, 0, 0, 0, 0,
                0.0, 0.0, false,
                false, 8.0, 1.0, 25.0,
                2, 5, 1.5, 5, true, false, true, 10));

        var imsDto = new ImplementSteerStatusDto(
            Enabled: true,
            LinkageType: 2,
            ReceiverSource: 3,
            ReceiverPort: 2228,
            ReceiverConnected: true,
            FixQuality: 4,
            FixRateHz: 20.0,
            FixAgeSec: 0.05,
            HealthStatus: 1,
            EstimatorValid: true,
            RollSource: 1,
            BorrowedRollWarning: true,
            MapHealthStatus: 1,
            TerrainCells: 640,
            TerrainHealedStamps: 14,
            WorkingPointErrorM: -0.024,
            TractorCrossTrackM: 0.185,
            HitchJointAngleDeg: -4.25,
            SecondHitchJointAngleDeg: 0.0,
            CrabAngleDeg: 4.25,
            TractorSlipDeg: 1.85,
            ImplementSlipDeg: 3.40,
            SteeringEta: 0.91,
            TongueResidualM: 0.008,
            TrustGateStatus: 0,
            LearnedWindows: 42,
            LearnedDistanceM: 315.5,
            ImplementLearnedTrust: 0.78,
            TractorLearnedTrust: 0.71,
            LearnedSteeringEta: 0.92,
            PairingKey: "Tractor8R + Planter16R",
            DisengageReason: "AutoSteer disengaged - test check");

        var status = new StatusDto(
            FixQuality: 4, FixQualityText: "RTK Fixed", Age: 0.5, SatelliteCount: 18,
            IsMetric: true, GpsOk: true, ImuOk: true, AutoSteerOk: true, MachineOk: true,
            ImuIp: "", AutoSteerIp: "", MachineIp: "",
            GpsConfigured: true, ImuConfigured: true, AutoSteerConfigured: true, MachineConfigured: true,
            JobName: "Planting", WorkedAreaSqM: 1200.0,
            Latitude: 41.25, Longitude: -95.41, Altitude: 310.0, Hdop: 0.7,
            SimEnabled: false, SimSpeedKph: 19.3, SimSteerAngle: 1.2, Sim10x: false,
            ActualSteerAngle: 1.1, SensorPercent: 10.0, SetSteerAngle: 1.2, FreeDriveAngle: 0.0, SteerFreeDrive: false,
            SmartWasCollecting: false, SmartWasSamples: 0, SmartWasMean: 0, SmartWasMedian: 0, SmartWasStdDev: 0, SmartWasOffsetDeg: 0, SmartWasConfidence: 0, SmartWasValid: false,
            GpsIp: "192.168.5.120", ModuleSubnet: "192.168.5", HostIps: "192.168.5.1",
            NtripConnected: true, NtripStatus: "Connected", NtripBytes: 4096,
            NtripDestination: "192.168.5.120:2233", NtripUnicast: true, RtcmBroadcast: false, NtripEnabled: true, NtripTestStatus: "",
            SimPanelVisible: false, DriftEasting: 0, DriftNorthing: 0, UnsavedCoveragePrompt: false,
            DevOverlay: false, GpsToPgnLatencyMs: 0.8, GpsSentence: "PAOGI", DualHeadingMissing: false,
            ImplementSteer: imsDto);

        byte[] cfgBytes = WireCodec.EncodeConfig(cfg);
        byte[] statusBytes = WireCodec.EncodeStatus(status);

        string transportJs = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        string script = $$"""
            let capturedSocket = null;
            globalThis.location = { protocol: 'http:', host: '127.0.0.1:5174' };
            globalThis.performance = { now: () => 1000 };
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.addEventListener = () => {};
            globalThis.setInterval = () => 1;
            globalThis.clearInterval = () => {};
            globalThis.setTimeout = () => 1;
            globalThis.WebSocket = class {
              constructor() { this.readyState = 1; capturedSocket = this; }
              send() {}
              close() {}
            };
            globalThis.window = globalThis;
            {{transportJs}}
            let decodedCfg = null, decodedStatus = null;
            const transport = window.RemoteTransport.create({
              onConfig: c => { decodedCfg = c; },
              onStatusBar: s => { decodedStatus = s; }
            });
            transport.start();
            const b1 = Buffer.from('{{Convert.ToBase64String(cfgBytes)}}', 'base64');
            const b2 = Buffer.from('{{Convert.ToBase64String(statusBytes)}}', 'base64');
            capturedSocket.onmessage({ data: b1.buffer.slice(b1.byteOffset, b1.byteOffset + b1.byteLength) });
            capturedSocket.onmessage({ data: b2.buffer.slice(b2.byteOffset, b2.byteOffset + b2.byteLength) });
            process.stdout.write(JSON.stringify({ tool: decodedCfg.tool, ims: decodedStatus.implementSteer }));
            """;

        string tempFile = Path.Combine(Path.GetTempPath(), $"implsteer-wire-{Guid.NewGuid():N}.js");
        File.WriteAllText(tempFile, script);
        try
        {
            var psi = new ProcessStartInfo("node")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(tempFile);
            Process p;
            try { p = Process.Start(psi)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.That(p.ExitCode, Is.Zero, stderr);

            using var doc = JsonDocument.Parse(stdout);
            var toolJson = doc.RootElement.GetProperty("tool");
            Assert.That(toolJson.GetProperty("isPassiveSteerEnabled").GetBoolean(), Is.True);
            Assert.That(toolJson.GetProperty("implementAntennaHeight").GetDouble(), Is.EqualTo(2.15).Within(1e-6));
            Assert.That(toolJson.GetProperty("implementAntennaBehindAxle").GetDouble(), Is.EqualTo(-0.35).Within(1e-6));
            Assert.That(toolJson.GetProperty("implementAntennaOffset").GetDouble(), Is.EqualTo(0.12).Within(1e-6));
            Assert.That(toolJson.GetProperty("tankRearHitchLength").GetDouble(), Is.EqualTo(1.05).Within(1e-6));
            Assert.That(toolJson.GetProperty("implementReceiverSource").GetInt32(), Is.EqualTo(3));
            Assert.That(toolJson.GetProperty("implementReceiverPort").GetInt32(), Is.EqualTo(2228));

            var imsJson = doc.RootElement.GetProperty("ims");
            Assert.That(imsJson.GetProperty("enabled").GetBoolean(), Is.True);
            Assert.That(imsJson.GetProperty("linkageType").GetInt32(), Is.EqualTo(2));
            Assert.That(imsJson.GetProperty("receiverPort").GetInt32(), Is.EqualTo(2228));
            Assert.That(imsJson.GetProperty("borrowedRollWarning").GetBoolean(), Is.True);
            Assert.That(imsJson.GetProperty("terrainCells").GetInt32(), Is.EqualTo(640));
            Assert.That(imsJson.GetProperty("terrainHealedStamps").GetInt32(), Is.EqualTo(14));
            Assert.That(imsJson.GetProperty("workingPointErrorM").GetDouble(), Is.EqualTo(-0.024).Within(1e-4));
            Assert.That(imsJson.GetProperty("learnedWindows").GetInt32(), Is.EqualTo(42));
            Assert.That(imsJson.GetProperty("pairingKey").GetString(), Is.EqualTo("Tractor8R + Planter16R"));
            Assert.That(imsJson.GetProperty("disengageReason").GetString(), Is.EqualTo("AutoSteer disengaged - test check"));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Test]
    public void WireCodec_TickFrameWithImplementSteerXte_DecodesIdenticallyInTransportJs()
    {
        var tick = new TickDto(
            SceneVersion: 7,
            Pose: new PoseDto(10.0, 20.0, 0.5, 5.0),
            Fix: 4,
            Sections: new byte[] { 2, 2 },
            CrossTrackError: 0.076,
            GuidanceActive: true,
            LineLabel: "↑2R",
            ActiveTrackName: "AB1",
            ToolE: 9.5, ToolN: 16.0, ToolHeading: 0.48, ToolReady: true,
            IsAutoSteerEngaged: true, AutoSteerAvailable: true, IsContourMode: false,
            IsSectionAutoMaster: true, IsSectionManualAll: false, IsYouTurnEnabled: false,
            TurnIsLeft: false, DistanceToTrigger: 0.0, IsActiveTrackClosed: false,
            Roll: 1.5,
            HeadlandOn: false, SectionInHeadland: false, AutoTrack: false,
            SkipRows: 0, SkipMode: 0, TramMode: 0,
            HeadlandProximityDistance: -1.0, HeadlandProximityWarning: false,
            SteerAngleError: 0.0,
            ChartSetSteer: 0.0, ChartActualSteer: 0.0, ChartPwm: 0.0, ChartImuHeading: 0.0,
            HitchE: 9.8, HitchN: 18.5, VehicleSteerAngle: 0.0,
            HostMs: 1234.5, IsYouTurnExecuting: false, PassNumber: 1,
            NudgeOffset: 0.0, RefNudgeMoved: 0.0, RefNudgePending: false,
            SmoothOpen: false, SmoothCount: 0,
            HasGoal: false, GoalE: 0.0, GoalN: 0.0,
            IsReverse: false, ModuleNotSteering: false,
            ChartGpsHeading: 0.0, TramLights: 0, IsOutOfBounds: false,
            ContourAhead: 0, ContourAheadM: 0.0,
            HasImplementSteerXte: true,
            TractorCrossTrackM: -0.61,
            ImplementCrossTrackM: 0.076);

        byte[] tickBytes = WireCodec.EncodeTick(tick);
        string transportJs = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        string script = $$"""
            let capturedSocket = null;
            globalThis.location = { protocol: 'http:', host: '127.0.0.1:5174' };
            globalThis.performance = { now: () => 1000 };
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.addEventListener = () => {};
            globalThis.setInterval = () => 1;
            globalThis.clearInterval = () => {};
            globalThis.setTimeout = () => 1;
            globalThis.WebSocket = class {
              constructor() { this.readyState = 1; capturedSocket = this; }
              send() {}
              close() {}
            };
            globalThis.window = globalThis;
            {{transportJs}}
            let decodedTick = null;
            const transport = window.RemoteTransport.create({
              onTick: t => { decodedTick = t; }
            });
            transport.start();
            const b = Buffer.from('{{Convert.ToBase64String(tickBytes)}}', 'base64');
            capturedSocket.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength) });
            process.stdout.write(JSON.stringify({
              hasImplXte: decodedTick.hasImplXte,
              tractorXte: decodedTick.tractorXte,
              implXte: decodedTick.implXte
            }));
            """;

        string tempFile = Path.Combine(Path.GetTempPath(), $"implsteer-tick-wire-{Guid.NewGuid():N}.js");
        File.WriteAllText(tempFile, script);
        try
        {
            var psi = new ProcessStartInfo("node")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(tempFile);
            Process p;
            try { p = Process.Start(psi)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.That(p.ExitCode, Is.Zero, stderr);

            using var doc = JsonDocument.Parse(stdout);
            Assert.That(doc.RootElement.GetProperty("hasImplXte").GetBoolean(), Is.True);
            Assert.That(doc.RootElement.GetProperty("tractorXte").GetDouble(), Is.EqualTo(-0.61).Within(1e-4));
            Assert.That(doc.RootElement.GetProperty("implXte").GetDouble(), Is.EqualTo(0.076).Within(1e-4));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }
}
