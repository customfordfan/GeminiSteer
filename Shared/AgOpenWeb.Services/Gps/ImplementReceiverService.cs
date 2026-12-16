// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Gps;

/// <summary>
/// Dedicated GNSS ingestion service for the implement GPS receiver stream (10/20/50+ Hz).
/// Isolates implement NMEA / Unicore INS fixes from the tractor's <see cref="AutoSteer.AutoSteerService"/>
/// state and buffers multi-rate packets in a pre-allocated ring buffer for zero-allocation consumption.
///
/// <para><b>Thread:</b> Inbound datagrams are parsed under an internal ingest lock on the UDP receive
/// thread (either routed from <see cref="UdpCommunicationService"/> on ports 2222/2211 or received on
/// this service's own custom-port UDP socket). Buffered <see cref="ImplementGpsPacket"/> values are
/// drained on the GPS pipeline worker thread; status properties are read lock-free on the host/UI thread.</para>
/// </summary>
public sealed class ImplementReceiverService : IImplementReceiverService, IDisposable
{
    private const int RingCapacity = 32;
    private const int RingMask = RingCapacity - 1;
    private const double ConnectedTimeoutSec = 1.5;

    private readonly ConfigurationStore _configStore;
    private readonly ILogger<ImplementReceiverService> _logger;
    // Neutral store (RollZero = 0, IsRollInvert = false) so tractor cab AHRS trim never skews implement roll.
    private readonly ConfigurationStore _neutralAhrsStore = new();

    private readonly object _ingestLock = new();
    private readonly object _ringLock = new();
    private readonly object _socketLock = new();

    private NmeaLineSplitter _lineSplitter = new();
    private NmeaEpochAssembler _epochAssembler = new();
    private readonly ImplementGpsPacket[] _ring = new ImplementGpsPacket[RingCapacity];

    private VehicleState _parseState;
    private long _sequence;
    private long _lastFixStopwatchTicks;
    private string? _remoteAddress;

    // Monotonic receiver-clock anchor for NMEA hhmmss.sss wraparound and untimed INS logs
    private readonly long _anchorUtcEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly long _anchorStopwatchTicks = Stopwatch.GetTimestamp();
    private int _lastNmeaTimeOfDayMs = -1;
    private long _nmeaDayBaseEpochMs;
    private bool _hasNmeaDayBase;

    private bool _isStarted;
    private bool _isDisposed;
    private Socket? _customSocket;
    private int _boundCustomPort;
    private readonly byte[] _customBuffer = new byte[1024];
    private EndPoint _customRemote = new IPEndPoint(IPAddress.Any, 0);

    public GpsSentenceMonitor Sentences { get; }

    public IReadOnlyList<DataQuality.IDataSensor> DataSensors => Sentences.DataSensors;

    public ImplementReceiverSourceMode ActiveSourceMode
    {
        get
        {
            int raw = _configStore.Connections.ImplementReceiverSource;
            return raw is >= 0 and <= 3
                ? (ImplementReceiverSourceMode)raw
                : ImplementReceiverSourceMode.Disabled;
        }
    }

    public int ActivePort => ActiveSourceMode switch
    {
        ImplementReceiverSourceMode.Gps2Port => UdpCommunicationService.Gps2Port,
        ImplementReceiverSourceMode.Gps1Port => UdpCommunicationService.Gps1Port,
        ImplementReceiverSourceMode.CustomUdpPort => _configStore.Connections.ImplementReceiverPort,
        _ => 0
    };

    public bool IsConnected
    {
        get
        {
            if (ActiveSourceMode == ImplementReceiverSourceMode.Disabled)
            {
                return false;
            }

            long lastTicks = Volatile.Read(ref _lastFixStopwatchTicks);
            if (lastTicks == 0)
            {
                return false;
            }

            return Stopwatch.GetElapsedTime(lastTicks).TotalSeconds <= ConnectedTimeoutSec;
        }
    }

    public string? RemoteAddress => Volatile.Read(ref _remoteAddress);

    public ImplementReceiverService(
        ConfigurationStore configStore,
        ILogger<ImplementReceiverService>? logger = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _logger = logger ?? NullLogger<ImplementReceiverService>.Instance;
        Sentences = new GpsSentenceMonitor(() => _configStore.Connections.ImplementGpsUpdateRate);
        _configStore.Connections.PropertyChanged += OnConnectionConfigChanged;
    }

    public void Start()
    {
        if (_isDisposed) return;
        _isStarted = true;
        RefreshCustomSocketBinding();
    }

    public void Stop()
    {
        _isStarted = false;
        CloseCustomSocket();
    }

    public void Reset()
    {
        lock (_ingestLock)
        {
            _lineSplitter = new NmeaLineSplitter();
            _epochAssembler = new NmeaEpochAssembler();
            _parseState = default;
            _lastNmeaTimeOfDayMs = -1;
            _hasNmeaDayBase = false;
        }

        lock (_ringLock)
        {
            Array.Clear(_ring, 0, _ring.Length);
            Volatile.Write(ref _sequence, 0);
        }

        Volatile.Write(ref _lastFixStopwatchTicks, 0);
        Volatile.Write(ref _remoteAddress, null);
        Sentences.Reset();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ShouldInterceptUdpSource(GpsSource source)
    {
        // Intercept the configured shared GPS bridge port whenever Passive Implement Steering is enabled,
        // or whenever Gps2 (:2222) / Gps1 (:2211) is dedicated to the implement receiver while enabled.
        if (!_configStore.Tool.IsPassiveSteerEnabled)
        {
            return false;
        }

        return ActiveSourceMode switch
        {
            ImplementReceiverSourceMode.Gps2Port => source == GpsSource.Gps2,
            ImplementReceiverSourceMode.Gps1Port => source == GpsSource.Gps1,
            _ => false
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void ProcessGpsDatagram(ReadOnlySpan<byte> datagram, GpsSource source, IPEndPoint? remoteEndPoint = null)
    {
        if (ActiveSourceMode == ImplementReceiverSourceMode.Disabled)
        {
            return;
        }

        if (remoteEndPoint != null)
        {
            string? current = Volatile.Read(ref _remoteAddress);
            // Avoid per-packet string allocation once the sender IP matches
            if (current == null)
            {
                Volatile.Write(ref _remoteAddress, remoteEndPoint.Address.ToString());
            }
        }

        lock (_ingestLock)
        {
            foreach (var line in _lineSplitter.Lines(datagram, source))
            {
                bool parsed = NmeaParserServiceFast.TryParseIntoState(
                    line,
                    ref _parseState,
                    _neutralAhrsStore,
                    _epochAssembler,
                    out var parseResult);

                Sentences.Record(line, parseResult);
                if (!parsed)
                {
                    continue;
                }

                long nowTicks = Stopwatch.GetTimestamp();
                long epochMs = ResolveReceiverEpochMs(_parseState.UtcTimeOfDayMs, nowTicks);

                var packet = new ImplementGpsPacket(
                    sequence: 0, // assigned in AppendPacket
                    utcEpochMs: epochMs,
                    receivedStopwatchTicks: nowTicks,
                    latitude: _parseState.Latitude,
                    longitude: _parseState.Longitude,
                    altitude: _parseState.Altitude,
                    easting: 0.0,
                    northing: 0.0,
                    speedMps: _parseState.Speed,
                    headingDeg: _parseState.Heading,
                    rollDeg: _parseState.Roll,
                    pitchDeg: _parseState.Pitch,
                    yawRateDegS: _parseState.YawRate,
                    hdop: _parseState.Hdop,
                    differentialAge: _parseState.DifferentialAge,
                    fixQuality: _parseState.FixQuality,
                    satellites: _parseState.Satellites,
                    sentenceType: _parseState.SentenceType,
                    hasLocalCoordinates: false,
                    rollValid: _parseState.RollValid,
                    imuValid: _parseState.ImuValid,
                    hasDualHeading: _parseState.HasDualHeading);

                AppendPacket(in packet);
            }
        }
    }

    public void PushGpsData(GpsData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (ActiveSourceMode == ImplementReceiverSourceMode.Disabled)
        {
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        long epochMs = data.UtcEpochMs > 0
            ? data.UtcEpochMs
            : (data.UtcTimeOfDayMs >= 0
                ? ResolveReceiverEpochMs(data.UtcTimeOfDayMs, nowTicks)
                : ResolveMonotonicEpochMs(nowTicks));

        var pos = data.CurrentPosition;
        bool hasLocal = pos.Easting != 0.0 || pos.Northing != 0.0 || (pos.Latitude == 0.0 && pos.Longitude == 0.0);

        var packet = new ImplementGpsPacket(
            sequence: 0,
            utcEpochMs: epochMs,
            receivedStopwatchTicks: nowTicks,
            latitude: pos.Latitude,
            longitude: pos.Longitude,
            altitude: pos.Altitude,
            easting: pos.Easting,
            northing: pos.Northing,
            speedMps: pos.Speed,
            headingDeg: pos.Heading,
            rollDeg: data.ImuRoll,
            pitchDeg: data.ImuPitch,
            yawRateDegS: data.ImuYawRate,
            hdop: data.Hdop,
            differentialAge: data.DifferentialAge,
            fixQuality: data.IsValid ? data.FixQuality : 0,
            satellites: data.SatellitesInUse,
            sentenceType: data.SentenceType,
            hasLocalCoordinates: hasLocal,
            rollValid: data.RollValid,
            imuValid: data.ImuValid,
            hasDualHeading: data.HasDualHeading);

        AppendPacket(in packet);
    }

    public void PushSimulatedFix(SimulatedReceiverFix fix)
    {
        if (ActiveSourceMode == ImplementReceiverSourceMode.Disabled)
        {
            return;
        }

        const double RadToDeg = 180.0 / Math.PI;
        long nowTicks = Stopwatch.GetTimestamp();
        bool rollValid = fix.RollSource == ImplementRollSource.Sensor && double.IsFinite(fix.RollRad);

        var packet = new ImplementGpsPacket(
            sequence: 0,
            utcEpochMs: fix.UtcEpochMs,
            receivedStopwatchTicks: nowTicks,
            latitude: 0.0,
            longitude: 0.0,
            altitude: fix.AltitudeM,
            easting: fix.Easting,
            northing: fix.Northing,
            speedMps: fix.SpeedMs,
            headingDeg: fix.HeadingRad * RadToDeg,
            rollDeg: fix.RollRad * RadToDeg,
            pitchDeg: fix.PitchRad * RadToDeg,
            yawRateDegS: 0.0,
            hdop: 0.8,
            differentialAge: 0.5,
            fixQuality: fix.IsRtkFixed ? 4 : 1,
            satellites: 18,
            sentenceType: GpsSentenceType.Paogi,
            hasLocalCoordinates: true,
            rollValid: rollValid,
            imuValid: rollValid,
            hasDualHeading: fix.HeadingRad != 0.0,
            hasExplicitRollSource: true,
            explicitRollSource: fix.RollSource);

        AppendPacket(in packet);
    }

    public bool TryGetLatestPacket(out ImplementGpsPacket packet)
    {
        lock (_ringLock)
        {
            if (_sequence <= 0)
            {
                packet = default;
                return false;
            }

            packet = _ring[(int)((_sequence - 1) & RingMask)];
            return true;
        }
    }

    public int DrainNewPackets(ref long lastConsumedSequence, Span<ImplementGpsPacket> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        lock (_ringLock)
        {
            long head = _sequence;
            if (head <= 0 || lastConsumedSequence >= head)
            {
                if (lastConsumedSequence > head)
                {
                    // Service was reset since last drain
                    lastConsumedSequence = head;
                }
                return 0;
            }

            long oldestAvailable = Math.Max(1L, head - RingCapacity + 1L);
            long startSeq = Math.Max(lastConsumedSequence + 1L, oldestAvailable);
            long availableCount = head - startSeq + 1L;
            if (availableCount > destination.Length)
            {
                // Keep the most recent fixes that fit in destination
                startSeq = head - destination.Length + 1L;
                availableCount = destination.Length;
            }

            int count = (int)availableCount;
            for (int i = 0; i < count; i++)
            {
                long seq = startSeq + i;
                destination[i] = _ring[(int)((seq - 1L) & RingMask)];
            }

            lastConsumedSequence = head;
            return count;
        }
    }

    private void AppendPacket(in ImplementGpsPacket template)
    {
        lock (_ringLock)
        {
            long nextSeq = _sequence + 1L;
            var stamped = new ImplementGpsPacket(
                sequence: nextSeq,
                utcEpochMs: template.UtcEpochMs,
                receivedStopwatchTicks: template.ReceivedStopwatchTicks,
                latitude: template.Latitude,
                longitude: template.Longitude,
                altitude: template.Altitude,
                easting: template.Easting,
                northing: template.Northing,
                speedMps: template.SpeedMps,
                headingDeg: template.HeadingDeg,
                rollDeg: template.RollDeg,
                pitchDeg: template.PitchDeg,
                yawRateDegS: template.YawRateDegS,
                hdop: template.Hdop,
                differentialAge: template.DifferentialAge,
                fixQuality: template.FixQuality,
                satellites: template.Satellites,
                sentenceType: template.SentenceType,
                hasLocalCoordinates: template.HasLocalCoordinates,
                rollValid: template.RollValid,
                imuValid: template.ImuValid,
                hasDualHeading: template.HasDualHeading,
                hasExplicitRollSource: template.HasExplicitRollSource,
                explicitRollSource: template.ExplicitRollSource);

            _ring[(int)((nextSeq - 1L) & RingMask)] = stamped;
            Volatile.Write(ref _sequence, nextSeq);
        }

        if (template.FixQuality > 0)
        {
            Volatile.Write(ref _lastFixStopwatchTicks, template.ReceivedStopwatchTicks);
        }
    }

    private long ResolveReceiverEpochMs(int timeOfDayMs, long nowTicks)
    {
        if (timeOfDayMs < 0)
        {
            return ResolveMonotonicEpochMs(nowTicks);
        }

        if (!_hasNmeaDayBase)
        {
            long fullEpoch = NmeaParserServiceFast.ComputeUtcEpochMs(timeOfDayMs);
            _nmeaDayBaseEpochMs = fullEpoch - timeOfDayMs;
            _lastNmeaTimeOfDayMs = timeOfDayMs;
            _hasNmeaDayBase = true;
            return fullEpoch;
        }

        // Midnight rollover: e.g. 86,399,900 ms -> 0 ms
        if (_lastNmeaTimeOfDayMs - timeOfDayMs > 43_200_000)
        {
            _nmeaDayBaseEpochMs += 86_400_000L;
        }
        else if (timeOfDayMs - _lastNmeaTimeOfDayMs > 43_200_000)
        {
            _nmeaDayBaseEpochMs -= 86_400_000L;
        }

        _lastNmeaTimeOfDayMs = timeOfDayMs;
        return _nmeaDayBaseEpochMs + timeOfDayMs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long ResolveMonotonicEpochMs(long nowTicks)
    {
        long elapsedMs = (long)Math.Round(Stopwatch.GetElapsedTime(_anchorStopwatchTicks, nowTicks).TotalMilliseconds);
        return _anchorUtcEpochMs + elapsedMs;
    }

    private void OnConnectionConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionConfig.ImplementReceiverSource)
            or nameof(ConnectionConfig.ImplementReceiverPort))
        {
            RefreshCustomSocketBinding();
        }
    }

    private void RefreshCustomSocketBinding()
    {
        lock (_socketLock)
        {
            if (!_isStarted || _isDisposed || ActiveSourceMode != ImplementReceiverSourceMode.CustomUdpPort)
            {
                CloseCustomSocketLocked();
                return;
            }

            int desiredPort = _configStore.Connections.ImplementReceiverPort;
            if (desiredPort is < 1 or > 65535 ||
                desiredPort == UdpCommunicationService.ModulePort ||
                desiredPort == UdpCommunicationService.Gps1Port ||
                desiredPort == UdpCommunicationService.Gps2Port ||
                desiredPort == UdpCommunicationService.AgOpenGpsLoopbackPort)
            {
                CloseCustomSocketLocked();
                return;
            }

            if (_customSocket != null && _boundCustomPort == desiredPort)
            {
                return;
            }

            CloseCustomSocketLocked();

            try
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer, 65536);
                if (OperatingSystem.IsWindows())
                {
                    const int SIO_UDP_CONNRESET = -1744830452;
                    sock.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null);
                }

                sock.Bind(new IPEndPoint(IPAddress.Any, desiredPort));
                _customSocket = sock;
                _boundCustomPort = desiredPort;
                BeginCustomReceive(sock);
                _logger.LogInformation("[ImplementReceiver] Listening for implement GPS NMEA on UDP port {Port}", desiredPort);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[ImplementReceiver] Failed to bind custom UDP port {Port}: {Message}", desiredPort, ex.Message);
                CloseCustomSocketLocked();
            }
        }
    }

    private void BeginCustomReceive(Socket sock)
    {
        try
        {
            sock.BeginReceiveFrom(_customBuffer, 0, _customBuffer.Length, SocketFlags.None,
                ref _customRemote, OnCustomReceiveCallback, sock);
        }
        catch
        {
            // Socket closed during rebind or shutdown
        }
    }

    private void OnCustomReceiveCallback(IAsyncResult ar)
    {
        var sock = (Socket)ar.AsyncState!;
        try
        {
            int bytes = sock.EndReceiveFrom(ar, ref _customRemote);
            if (bytes > 0)
            {
                var span = _customBuffer.AsSpan(0, bytes);
                if (NmeaLineSplitter.IsTextDatagram(span))
                {
                    ProcessGpsDatagram(span, GpsSource.Gps2, _customRemote as IPEndPoint);
                }
            }
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ImplementReceiver] Receive error: {ex.Message}");
        }

        if (ReferenceEquals(sock, _customSocket) && _isStarted && !_isDisposed)
        {
            BeginCustomReceive(sock);
        }
    }

    private void CloseCustomSocket()
    {
        lock (_socketLock)
        {
            CloseCustomSocketLocked();
        }
    }

    private void CloseCustomSocketLocked()
    {
        var sock = _customSocket;
        _customSocket = null;
        _boundCustomPort = 0;
        if (sock != null)
        {
            try { sock.Close(); sock.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _configStore.Connections.PropertyChanged -= OnConnectionConfigChanged;
        CloseCustomSocket();
    }
}
