// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.DataQuality;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// Zero-allocation <see cref="IImplementReceiverService"/> adapter that feeds Claudesteer's
/// <see cref="ImplementSteerLink"/> (<see cref="ImplementGpsFix"/> from UDP 9990,
/// <c>RealisticSimulation</c>, or <c>SimulatedImplementGps</c>) into GeminiSteer's
/// <see cref="PassiveImplementSteerService"/> ring buffer.
/// </summary>
public sealed class ClaudesteerImplementReceiverBridge : IImplementReceiverService
{
    private const int RingCapacity = 64;
    private const double KnotsToMps = 0.5144444444444444;
    private const long DayMs = 86_400_000L;

    private readonly ImplementSteerLink _link;
    private readonly ConfigurationStore _configStore;
    private readonly GpsSentenceMonitor _sentences = new();
    private readonly ImplementGpsPacket[] _ring = new ImplementGpsPacket[RingCapacity];
    private readonly object _lock = new();

    private long _sequence;
    private int _writeIndex;
    private int _count;
    private bool _hasLatest;
    private ImplementGpsPacket _latest;
    private int _lastFixCs = -1;
    private long _utcDayBaseMs;
    private long _dayOffsetMs;

    public ClaudesteerImplementReceiverBridge(ImplementSteerLink link, ConfigurationStore configStore)
    {
        _link = link ?? throw new ArgumentNullException(nameof(link));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
    }

    public ImplementReceiverSourceMode ActiveSourceMode =>
        _configStore.Connections.ImplementGpsEnabled
            ? ImplementReceiverSourceMode.CustomUdpPort
            : ImplementReceiverSourceMode.Disabled;

    public int ActivePort => ImplementGpsReceiver.Port;

    public bool IsConnected => _configStore.Connections.ImplementGpsEnabled && _hasLatest;

    public string? RemoteAddress => _configStore.Connections.ImplementGpsEnabled ? "UDP:9990" : null;

    public GpsSentenceMonitor Sentences => _sentences;

    public IReadOnlyList<IDataSensor> DataSensors => Array.Empty<IDataSensor>();

    public void Start() { }

    public void Stop() { }

    public void Reset()
    {
        lock (_lock)
        {
            _sequence = 0;
            _writeIndex = 0;
            _count = 0;
            _hasLatest = false;
            _latest = default;
            _lastFixCs = -1;
            _utcDayBaseMs = 0;
            _dayOffsetMs = 0;
        }
        _sentences.Reset();
    }

    public bool ShouldInterceptUdpSource(GpsSource source) => false;

    public void ProcessGpsDatagram(ReadOnlySpan<byte> datagram, GpsSource source, IPEndPoint? remoteEndPoint = null)
    {
        if (ImplementGpsSentence.TryParse(datagram, out var fix))
        {
            EnqueueFix(fix);
        }
    }

    /// <summary>
    /// Drains all pending fixes from <see cref="ImplementSteerLink"/> into the ring buffer.
    /// Zero steady-state heap allocations.
    /// </summary>
    public int IngestFromLink()
    {
        int ingested = 0;
        while (_link.TryTakeFix(out var heard))
        {
            EnqueueFix(heard.Fix);
            ingested++;
        }
        return ingested;
    }

    public void PushGpsData(GpsData data)
    {
        long utcMs = data.UtcEpochMs > 0
            ? data.UtcEpochMs
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pkt = new ImplementGpsPacket(
            sequence: 0,
            utcEpochMs: utcMs,
            receivedStopwatchTicks: Stopwatch.GetTimestamp(),
            latitude: data.CurrentPosition.Latitude,
            longitude: data.CurrentPosition.Longitude,
            altitude: data.CurrentPosition.Altitude,
            easting: 0.0,
            northing: 0.0,
            speedMps: double.IsFinite(data.CurrentPosition.Speed) ? data.CurrentPosition.Speed : 0.0,
            headingDeg: double.IsFinite(data.CurrentPosition.Heading) ? data.CurrentPosition.Heading : 0.0,
            rollDeg: double.IsFinite(data.ImuRoll) ? data.ImuRoll : 0.0,
            pitchDeg: double.IsFinite(data.ImuPitch) ? data.ImuPitch : 0.0,
            yawRateDegS: double.IsFinite(data.ImuYawRate) ? data.ImuYawRate : 0.0,
            hdop: double.IsFinite(data.Hdop) ? data.Hdop : 0.0,
            differentialAge: double.IsFinite(data.DifferentialAge) ? data.DifferentialAge : 0.0,
            fixQuality: data.FixQuality,
            satellites: data.SatellitesInUse,
            sentenceType: data.SentenceType,
            hasLocalCoordinates: false,
            rollValid: data.RollValid,
            imuValid: data.ImuValid,
            hasDualHeading: data.HasDualHeading);

        AppendPacket(in pkt);
    }

    public void PushSimulatedFix(SimulatedReceiverFix fix)
    {
        bool rollValid = fix.RollSource == ImplementRollSource.Sensor && double.IsFinite(fix.RollDeg);
        var pkt = new ImplementGpsPacket(
            sequence: 0,
            utcEpochMs: fix.UtcEpochMs,
            receivedStopwatchTicks: Stopwatch.GetTimestamp(),
            latitude: 0.0,
            longitude: 0.0,
            altitude: fix.AltitudeM,
            easting: fix.Easting,
            northing: fix.Northing,
            speedMps: fix.SpeedMs,
            headingDeg: double.IsFinite(fix.HeadingDeg) ? fix.HeadingDeg : 0.0,
            rollDeg: rollValid ? fix.RollDeg : 0.0,
            pitchDeg: double.IsFinite(fix.PitchDeg) ? fix.PitchDeg : 0.0,
            yawRateDegS: 0.0,
            hdop: 0.8,
            differentialAge: 0.5,
            fixQuality: fix.IsRtkFixed ? 4 : 1,
            satellites: 18,
            sentenceType: GpsSentenceType.Paogi,
            hasLocalCoordinates: true,
            rollValid: rollValid,
            imuValid: rollValid,
            hasDualHeading: fix.HasDualHeading,
            hasExplicitRollSource: true,
            explicitRollSource: fix.RollSource);

        AppendPacket(in pkt);
    }

    public bool TryGetLatestPacket(out ImplementGpsPacket packet)
    {
        lock (_lock)
        {
            if (!_hasLatest)
            {
                packet = default;
                return false;
            }
            packet = _latest;
            return true;
        }
    }

    public int DrainNewPackets(ref long lastConsumedSequence, Span<ImplementGpsPacket> destination)
    {
        if (destination.Length == 0)
            return 0;

        lock (_lock)
        {
            if (_count == 0 || _sequence <= lastConsumedSequence)
                return 0;

            int oldestIdx = (_writeIndex - _count + RingCapacity) % RingCapacity;
            int copied = 0;
            for (int i = 0; i < _count && copied < destination.Length; i++)
            {
                int idx = (oldestIdx + i) % RingCapacity;
                ref readonly var pkt = ref _ring[idx];
                if (pkt.Sequence <= lastConsumedSequence)
                    continue;
                destination[copied++] = pkt;
                lastConsumedSequence = pkt.Sequence;
            }
            return copied;
        }
    }

    private void EnqueueFix(in ImplementGpsFix fix)
    {
        var c = _configStore.Connections;
        long utcMs = ResolveUtcEpochMs(fix.TimeCentiseconds);
        bool rollValid = double.IsFinite(fix.Roll);
        double rollDeg = rollValid
            ? (c.ImplementGpsRollInvert ? -fix.Roll : fix.Roll) - c.ImplementGpsRollZero
            : 0.0;
        double headingDeg = double.IsFinite(fix.Heading) ? fix.Heading : 0.0;
        double speedMps = double.IsFinite(fix.SpeedKnots) ? fix.SpeedKnots * KnotsToMps : 0.0;
        var sentence = fix.IsPaogi ? GpsSentenceType.Paogi : GpsSentenceType.Panda;

        var pkt = new ImplementGpsPacket(
            sequence: 0,
            utcEpochMs: utcMs,
            receivedStopwatchTicks: Stopwatch.GetTimestamp(),
            latitude: fix.Latitude,
            longitude: fix.Longitude,
            altitude: double.IsFinite(fix.Altitude) ? fix.Altitude : 0.0,
            easting: 0.0,
            northing: 0.0,
            speedMps: speedMps,
            headingDeg: headingDeg,
            rollDeg: rollDeg,
            pitchDeg: 0.0,
            yawRateDegS: 0.0,
            hdop: double.IsFinite(fix.Hdop) ? fix.Hdop : 0.0,
            differentialAge: double.IsFinite(fix.Age) ? fix.Age : 0.0,
            fixQuality: fix.FixQuality,
            satellites: fix.Satellites,
            sentenceType: sentence,
            hasLocalCoordinates: false,
            rollValid: rollValid,
            imuValid: rollValid || fix.HasDualHeading,
            hasDualHeading: fix.HasDualHeading);

        AppendPacket(in pkt);
    }

    private long ResolveUtcEpochMs(int timeCentiseconds)
    {
        if (timeCentiseconds < 0)
            return 0L;

        lock (_lock)
        {
            if (_utcDayBaseMs == 0)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var midnightUtc = new DateTimeOffset(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, TimeSpan.Zero);
                _utcDayBaseMs = midnightUtc.ToUnixTimeMilliseconds();
            }

            // Detect UTC midnight rollover (e.g., 23:59:59.9 -> 00:00:00.0).
            if (_lastFixCs >= 0 && timeCentiseconds + 4_320_000 < _lastFixCs)
                _dayOffsetMs += DayMs;

            _lastFixCs = timeCentiseconds;
            return _utcDayBaseMs + _dayOffsetMs + timeCentiseconds * 10L;
        }
    }

    private void AppendPacket(in ImplementGpsPacket packet)
    {
        lock (_lock)
        {
            long seq = ++_sequence;
            var stamped = new ImplementGpsPacket(
                sequence: seq,
                utcEpochMs: packet.UtcEpochMs,
                receivedStopwatchTicks: packet.ReceivedStopwatchTicks,
                latitude: packet.Latitude,
                longitude: packet.Longitude,
                altitude: packet.Altitude,
                easting: packet.Easting,
                northing: packet.Northing,
                speedMps: packet.SpeedMps,
                headingDeg: packet.HeadingDeg,
                rollDeg: packet.RollDeg,
                pitchDeg: packet.PitchDeg,
                yawRateDegS: packet.YawRateDegS,
                hdop: packet.Hdop,
                differentialAge: packet.DifferentialAge,
                fixQuality: packet.FixQuality,
                satellites: packet.Satellites,
                sentenceType: packet.SentenceType,
                hasLocalCoordinates: packet.HasLocalCoordinates,
                rollValid: packet.RollValid,
                imuValid: packet.ImuValid,
                hasDualHeading: packet.HasDualHeading,
                hasExplicitRollSource: packet.HasExplicitRollSource,
                explicitRollSource: packet.ExplicitRollSource);

            _ring[_writeIndex] = stamped;
            _writeIndex = (_writeIndex + 1) % RingCapacity;
            if (_count < RingCapacity)
                _count++;
            _latest = stamped;
            _hasLatest = true;
        }
    }
}
