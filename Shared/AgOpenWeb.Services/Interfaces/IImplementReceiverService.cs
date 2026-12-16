// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using AgOpenWeb.Models;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Gps;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Immutable value-type snapshot of a single implement GPS receiver fix.
/// Designed for zero-allocation ring-buffer handoff from the UDP receive thread to the GPS cycle thread.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct ImplementGpsPacket
{
    public readonly long Sequence;
    public readonly long UtcEpochMs;
    public readonly long ReceivedStopwatchTicks;
    public readonly double Latitude;
    public readonly double Longitude;
    public readonly double Altitude;
    public readonly double Easting;
    public readonly double Northing;
    public readonly double SpeedMps;
    public readonly double HeadingDeg;
    public readonly double RollDeg;
    public readonly double PitchDeg;
    public readonly double YawRateDegS;
    public readonly double Hdop;
    public readonly double DifferentialAge;
    public readonly int FixQuality;
    public readonly int Satellites;
    public readonly GpsSentenceType SentenceType;
    public readonly ImplementRollSource ExplicitRollSource;
    public readonly bool HasExplicitRollSource;
    public readonly bool HasLocalCoordinates;
    public readonly bool RollValid;
    public readonly bool ImuValid;
    public readonly bool HasDualHeading;

    public ImplementGpsPacket(
        long sequence,
        long utcEpochMs,
        long receivedStopwatchTicks,
        double latitude,
        double longitude,
        double altitude,
        double easting,
        double northing,
        double speedMps,
        double headingDeg,
        double rollDeg,
        double pitchDeg,
        double yawRateDegS,
        double hdop,
        double differentialAge,
        int fixQuality,
        int satellites,
        GpsSentenceType sentenceType,
        bool hasLocalCoordinates,
        bool rollValid,
        bool imuValid,
        bool hasDualHeading,
        bool hasExplicitRollSource = false,
        ImplementRollSource explicitRollSource = ImplementRollSource.None)
    {
        Sequence = sequence;
        UtcEpochMs = utcEpochMs;
        ReceivedStopwatchTicks = receivedStopwatchTicks;
        Latitude = latitude;
        Longitude = longitude;
        Altitude = altitude;
        Easting = easting;
        Northing = northing;
        SpeedMps = speedMps;
        HeadingDeg = headingDeg;
        RollDeg = rollDeg;
        PitchDeg = pitchDeg;
        YawRateDegS = yawRateDegS;
        Hdop = hdop;
        DifferentialAge = differentialAge;
        FixQuality = fixQuality;
        Satellites = satellites;
        SentenceType = sentenceType;
        HasLocalCoordinates = hasLocalCoordinates;
        RollValid = rollValid;
        ImuValid = imuValid;
        HasDualHeading = hasDualHeading;
        HasExplicitRollSource = hasExplicitRollSource;
        ExplicitRollSource = explicitRollSource;
    }

    public bool IsRtkFixed => FixQuality == 4;
}

/// <summary>
/// Ingests NMEA / INS GNSS fixes from the implement GPS receiver stream (UDP port 2222, 2211, or
/// a custom UDP port) at 10/20/50+ Hz without colliding with the tractor GPS pipeline.
/// </summary>
public interface IImplementReceiverService
{
    ImplementReceiverSourceMode ActiveSourceMode { get; }
    int ActivePort { get; }
    bool IsConnected { get; }
    string? RemoteAddress { get; }
    GpsSentenceMonitor Sentences { get; }
    IReadOnlyList<DataQuality.IDataSensor> DataSensors { get; }

    void Start();
    void Stop();
    void Reset();

    /// <summary>
    /// True when datagrams arriving on <paramref name="source"/> inside <see cref="IUdpCommunicationService"/>
    /// belong to the implement receiver rather than the tractor receiver.
    /// </summary>
    bool ShouldInterceptUdpSource(GpsSource source);

    /// <summary>
    /// Zero-copy NMEA / Unicore ASCII datagram ingestion from UDP or serial-to-UDP bridge.
    /// </summary>
    void ProcessGpsDatagram(ReadOnlySpan<byte> datagram, GpsSource source, IPEndPoint? remoteEndPoint = null);

    /// <summary>
    /// Pushes a parsed <see cref="GpsData"/> packet into the implement receiver ring buffer.
    /// </summary>
    void PushGpsData(GpsData data);

    /// <summary>
    /// Pushes a pre-projected <see cref="SimulatedReceiverFix"/> into the implement receiver ring buffer.
    /// </summary>
    void PushSimulatedFix(SimulatedReceiverFix fix);

    /// <summary>
    /// Gets the most recently accepted implement GPS fix without heap allocation.
    /// </summary>
    bool TryGetLatestPacket(out ImplementGpsPacket packet);

    /// <summary>
    /// Drains all implement fixes with <c>Sequence &gt; lastConsumedSequence</c> in chronological order
    /// into <paramref name="destination"/>, updating <paramref name="lastConsumedSequence"/>.
    /// Allocates zero heap bytes.
    /// </summary>
    int DrainNewPackets(ref long lastConsumedSequence, Span<ImplementGpsPacket> destination);
}
