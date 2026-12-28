// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Simulation;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.Track;
using NSubstitute;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.ImplementSteer;

/// <summary>
/// End-to-end integration tests for the Claudesteer-to-GeminiSteer passive implement steering bridge:
/// $PANDA/$PAOGI + roll invert/zero through ImplementSteerLink -> ClaudesteerImplementReceiverBridge
/// -> PassiveImplementSteerService -> ImplementSteerView, SimulatedImplementGps driving the bridge,
/// ResetLearning() resetting the adaptive estimator, disengage safety, and HotPath 0 B allocation check.
/// </summary>
[TestFixture]
public class ClaudesteerBridgeIntegrationTests
{
    private const double OriginLat = 45.0;
    private const double OriginLon = -93.0;

    private string _tempDir = null!;
    private ConfigurationStore _config = null!;
    private IConfigurationService _configSvc = null!;
    private IFieldService _fieldSvc = null!;
    private IAutoSteerService _autoSteer = null!;
    private IGpsPipelineService _pipeline = null!;
    private ImplementSteerLink _link = null!;
    private ClaudesteerImplementReceiverBridge _bridge = null!;
    private PassiveImplementSteerService _passive = null!;
    private ImplementSteerService _facade = null!;
    private LocalPlane _plane = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "aow-cs-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _config = new ConfigurationStore();
        _config.Vehicle.Wheelbase = 2.8;
        _config.Vehicle.HitchLength = 1.5;
        _config.Vehicle.MaxSteerAngle = 35.0;
        _config.Vehicle.AntennaHeight = 2.8;
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Tool.IsToolTBT = false;
        _config.Tool.TrailingHitchLength = 4.0;
        _config.Tool.TrailingToolToPivotLength = 0.0;
        _config.Tool.Width = 6.0;
        _config.Connections.ImplementGpsEnabled = true;
        _config.Connections.ImplementGpsAntennaBehindHitch = 4.0;
        _config.Connections.ImplementGpsAntennaRight = 0.0;
        _config.Connections.ImplementGpsAntennaHeight = 2.0;
        _config.Connections.ImplementGpsRollInvert = false;
        _config.Connections.ImplementGpsRollZero = 0.0;
        _config.Guidance.IsPurePursuit = true;
        _config.ActiveVehicleProfileName = "BridgeTractor";
        _config.ActiveToolProfileName = "BridgePlanter";
        _config.ActiveImplementPairingProfile = null;

        _plane = new LocalPlane(new Wgs84(OriginLat, OriginLon), new SharedFieldProperties());
        _configSvc = Substitute.For<IConfigurationService>();
        _fieldSvc = Substitute.For<IFieldService>();
        _fieldSvc.ActiveField.Returns((Field?)null);
        _autoSteer = new AutoSteerService(
            new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(),
            new GpsService(),
            _config);
        _pipeline = Substitute.For<IGpsPipelineService>();

        _link = new ImplementSteerLink();
        _bridge = new ClaudesteerImplementReceiverBridge(_link, _config);
        _passive = new PassiveImplementSteerService(_config, _configSvc, _fieldSvc, _bridge, _autoSteer);
        _facade = new ImplementSteerService(_config, new InlineUiDispatcher(), new ManualUiTimerFactory(), _pipeline, passiveSteer: _passive, link: _link);
        _facade.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _facade.Stop();
        _passive.Dispose();
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private static string WithChecksum(string body)
    {
        int xor = 0;
        foreach (char ch in body) xor ^= ch;
        return $"${body}*{xor:X2}\r\n";
    }

    private Wgs84 LocalToWgs(double eastM, double northM) =>
        _plane.ConvertGeoCoordToWgs84(new GeoCoord(northM, eastM));

    private static string FormatNmeaLat(double latDeg, out char ns)
    {
        ns = latDeg >= 0 ? 'N' : 'S';
        double a = Math.Abs(latDeg);
        int deg = (int)a;
        double min = (a - deg) * 60.0;
        return $"{deg:00}{min:00.0000000}";
    }

    private static string FormatNmeaLon(double lonDeg, out char ew)
    {
        ew = lonDeg >= 0 ? 'E' : 'W';
        double a = Math.Abs(lonDeg);
        int deg = (int)a;
        double min = (a - deg) * 60.0;
        return $"{deg:000}{min:00.0000000}";
    }

    private string MakePaogi(double eastM, double northM, double headingDeg, double rollDeg, double speedMps, int timeCs)
    {
        var wgs = LocalToWgs(eastM, northM);
        string latS = FormatNmeaLat(wgs.Latitude, out char ns);
        string lonS = FormatNmeaLon(wgs.Longitude, out char ew);
        int hh = (timeCs / 360_000) % 24;
        int mm = (timeCs / 6_000) % 60;
        int ss = (timeCs / 100) % 60;
        int cs = timeCs % 100;
        double knots = speedMps / 0.5144444444444444;
        string body = FormattableString.Invariant(
            $"PAOGI,{hh:00}{mm:00}{ss:00}.{cs:00},{latS},{ns},{lonS},{ew},4,18,0.8,250.0,0.5,{knots:F2},{headingDeg:F2},{rollDeg:F2},0.0,0.0");
        return WithChecksum(body);
    }

    private string MakePanda(double eastM, double northM, double headingDeg, double rollDeg, double speedMps, int timeCs)
    {
        var wgs = LocalToWgs(eastM, northM);
        string latS = FormatNmeaLat(wgs.Latitude, out char ns);
        string lonS = FormatNmeaLon(wgs.Longitude, out char ew);
        int hh = (timeCs / 360_000) % 24;
        int mm = (timeCs / 6_000) % 60;
        int ss = (timeCs / 100) % 60;
        int cs = timeCs % 100;
        double knots = speedMps / 0.5144444444444444;
        int hdgTenths = (int)Math.Round(headingDeg * 10.0);
        int rollTenths = (int)Math.Round(rollDeg * 10.0);
        string body = FormattableString.Invariant(
            $"PANDA,{hh:00}{mm:00}{ss:00}.{cs:00},{latS},{ns},{lonS},{ew},4,18,0.8,250.0,0.5,{knots:F2},{hdgTenths},{rollTenths},0,0");
        return WithChecksum(body);
    }

    private GpsData MakeTractorData(double eastM, double northM, double headingDeg, double rollDeg, double speedMps, long epochMs, int timeOfDayMs)
    {
        var wgs = LocalToWgs(eastM, northM);
        return new GpsData
        {
            IsValid = true,
            FixQuality = 4,
            SatellitesInUse = 18,
            Hdop = 0.7,
            DifferentialAge = 0.4,
            ImuRoll = rollDeg,
            ImuPitch = 0.0,
            ImuYawRate = 0.0,
            ImuValid = true,
            HasDualHeading = true,
            RollValid = true,
            SentenceType = GpsSentenceType.Paogi,
            UtcEpochMs = epochMs,
            UtcTimeOfDayMs = timeOfDayMs,
            CurrentPosition = new Position
            {
                Latitude = wgs.Latitude,
                Longitude = wgs.Longitude,
                Altitude = 250.0,
                Easting = eastM,
                Northing = northM,
                Heading = headingDeg,
                Speed = speedMps,
            }
        };
    }

    [Test]
    public void Panda_and_Paogi_with_roll_invert_and_zero_flow_through_bridge_into_ring_buffer()
    {
        _config.Connections.ImplementGpsRollInvert = true;
        _config.Connections.ImplementGpsRollZero = 1.25;
        _link.SawTractorFix(roll: true, rtk: true);
        Assert.That(_facade.Set(true), Is.Null);

        byte[] pandaBytes = Encoding.ASCII.GetBytes(MakePanda(0.0, -5.5, 0.0, 3.0, 2.5, 120000));
        Assert.That(ImplementGpsSentence.TryParse(pandaBytes, out var pandaFix), Is.True);
        _link.Heard(pandaFix);

        byte[] paogiBytes = Encoding.ASCII.GetBytes(MakePaogi(0.0, -5.25, 0.0, -2.0, 2.5, 120010));
        Assert.That(ImplementGpsSentence.TryParse(paogiBytes, out var paogiFix), Is.True);
        _link.Heard(paogiFix);

        int drained = _bridge.IngestFromLink();
        Assert.That(drained, Is.EqualTo(2));

        Span<ImplementGpsPacket> buf = stackalloc ImplementGpsPacket[4];
        long seq = 0;
        int count = _bridge.DrainNewPackets(ref seq, buf);
        Assert.That(count, Is.EqualTo(2));

        // Roll = (invert ? -raw : raw) - zero
        Assert.That(buf[0].SentenceType, Is.EqualTo(GpsSentenceType.Panda));
        Assert.That(buf[0].RollDeg, Is.EqualTo(-3.0 - 1.25).Within(0.11));
        Assert.That(buf[1].SentenceType, Is.EqualTo(GpsSentenceType.Paogi));
        Assert.That(buf[1].RollDeg, Is.EqualTo(2.0 - 1.25).Within(0.01));
    }

    [Test]
    public void SimulatedImplementGps_drives_bridge_and_passive_steer_cycle_without_fallback()
    {
        _link.SawTractorFix(roll: true, rtk: true);
        Assert.That(_facade.Set(true), Is.Null);
        Assert.That(_config.Connections.ImplementSteerEnabled, Is.True);

        var sim = new SimulatedImplementGps(_config);
        var line = TrackModel.FromABLine("AB", new Vec3(0, -50, 0), new Vec3(0, 500, 0));
        var nowUtc = DateTimeOffset.UtcNow;
        var midnightUtc = new DateTimeOffset(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, TimeSpan.Zero);
        long baseEpoch = midnightUtc.ToUnixTimeMilliseconds() + 12 * 3_600_000L;
        double speed = 3.0;
        double dt = 0.1;
        bool sawSteer = false;

        for (int i = 0; i < 40; i++)
        {
            double north = i * speed * dt;
            double east = 0.25;
            var tractorWgs = LocalToWgs(east, north);
            string? sentence = sim.Step(tractorWgs, 0.0, speed, 0.0, dt, 250.0);
            if (!string.IsNullOrEmpty(sentence))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(sentence);
                if (ImplementGpsSentence.TryParse(bytes, out var fix))
                    _link.Heard(fix);
            }

            long epoch = baseEpoch + i * 100L;
            int todMs = 12 * 3_600_000 + i * 100;
            var td = MakeTractorData(east, north, 0.0, 0.0, speed, epoch, todMs);
            _passive.UpdateCycle(
                td, td.CurrentPosition, _plane,
                east, north, 0.0, 0.0, 0.0, 0.0,
                isReverse: false, autoSteerEngaged: true, isInYouTurn: false);

            var outcome = _passive.SolveLineGuidance(
                line, passNumber: 0, nudgeOffset: 0.0,
                isHeadingSameWay: true, isReverse: false, youTurnArmedWithPath: false);

            if (outcome.HasGuidance && !outcome.ShouldDisengage)
                sawSteer = true;
        }

        Assert.That(sawSteer, Is.True, "Passive steer should produce guidance through Claudesteer's SimulatedImplementGps + bridge.");

        int resetsBefore = _link.Resets;
        Assert.That(_facade.ResetLearning(), Is.Null);
        Assert.That(_link.Resets, Is.EqualTo(resetsBefore + 1));

        _pipeline.IsAutoSteerEngaged.Returns(false);
        Assert.That(_facade.Set(false), Is.Null);
        Assert.That(_passive.GetTelemetrySnapshot().IsEnabled, Is.False);
    }

    [Test, Category("HotPath")]
    public void Bridge_ingest_and_update_cycle_allocate_zero_bytes_in_steady_state()
    {
        _link.SawTractorFix(roll: true, rtk: true);
        Assert.That(_facade.Set(true), Is.Null);

        var nowUtc = DateTimeOffset.UtcNow;
        var midnightUtc = new DateTimeOffset(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, TimeSpan.Zero);
        long baseEpoch = midnightUtc.ToUnixTimeMilliseconds() + 12 * 3_600_000L;
        double speed = 2.5;
        double dt = 0.1;

        var prebuiltFixes = new ImplementGpsFix[200];
        var prebuiltTractor = new GpsData[200];
        for (int i = 0; i < 200; i++)
        {
            double north = i * speed * dt;
            byte[] raw = Encoding.ASCII.GetBytes(MakePaogi(0.0, north - 5.5, 0.0, 0.0, speed, 4320000 + i * 10));
            Assert.That(ImplementGpsSentence.TryParse(raw, out prebuiltFixes[i]), Is.True);
            prebuiltTractor[i] = MakeTractorData(0.0, north, 0.0, 0.0, speed, baseEpoch + i * 100L, 43_200_000 + i * 100);
        }

        // Warm up JIT and ring buffers
        for (int i = 0; i < 40; i++)
        {
            _link.Heard(prebuiltFixes[i]);
            _passive.UpdateCycle(
                prebuiltTractor[i], prebuiltTractor[i].CurrentPosition, _plane,
                0.0, i * speed * dt, 0.0, 0.0, 0.0, 0.0, false, true, false);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 40; i < 140; i++)
        {
            _link.Heard(prebuiltFixes[i]);
            _passive.UpdateCycle(
                prebuiltTractor[i], prebuiltTractor[i].CurrentPosition, _plane,
                0.0, i * speed * dt, 0.0, 0.0, 0.0, 0.0, false, true, false);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.EqualTo(0),
            $"Expected 0 B allocated across 100 steady-state bridge+UpdateCycle iterations, got {allocated} B.");
    }
}
