// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.DataQuality;
using AgOpenWeb.Services.Gps;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// The data quality sensors on what the implement's GPS board sends (UDP 9990): the checks the tractor's receiver has,
/// for the one <see cref="DataQualityMonitor"/>. They measure and tell; nothing is dropped, repaired or switched off by
/// them (what the steering can't use stops it by its own rules, <c>SteerStop</c>).
/// <para>The app's simulator's implement is not measured: its receiver is given none of this.</para>
/// <para><b>Threads.</b> <see cref="Sentence"/> and <see cref="Refused"/> on the thread that takes the board's datagrams,
/// nothing allocated; <see cref="Sensors"/> is read, and <see cref="Reset"/> called, on the host loop. Each sensor has
/// its own lock.</para>
/// </summary>
public sealed class ImplementGpsSensors
{
    private readonly StreamQualityMonitor _arrivals = new("Implement GPS positions");
    private readonly FixTimeSensor _times = new("Implement GPS position times");
    private readonly RefusedSentenceSensor _whole = new("Implement GPS sentences");

    /// <param name="tractorHz">The positions a second the app is set up for (<c>Connections.GpsUpdateRate</c>). Each
    /// implement fix is paired with the tractor's of the same receiver time, so the board is to send as often, but no more
    /// than <see cref="GpsSentenceMonitor.DefaultExpectedHz"/>: every other tractor fix of a faster receiver is enough.</param>
    public ImplementGpsSensors(Func<double> tractorHz)
    {
        var rate = new FixRateSensor("Implement GPS position rate", _arrivals,
            () => Math.Min(tractorHz(), GpsSentenceMonitor.DefaultExpectedHz));
        // a damaged sentence is a position that did not arrive: one message, from the sensor that knows why
        _arrivals.ExplainedBy = _whole;
        Sensors = new IDataSensor[] { _arrivals, _times, rate, _whole };
    }

    /// <summary>For the data quality monitor, the arrivals before the rate that builds on them.</summary>
    public IReadOnlyList<IDataSensor> Sensors { get; }

    /// <summary>A position sentence of the board followed. <paramref name="again"/>: the same fix a second time (heard by
    /// two links), which is one arrival and one time that is not newer.</summary>
    public void Sentence(in ImplementGpsFix fix, bool again, long timestamp)
    {
        _whole.Record(damaged: false, badChecksum: false, timestamp);
        _times.Record(fix.IsPaogi ? 1 : 0, fix.TimeCentiseconds, timestamp);
        if (!again) _arrivals.Record(timestamp);
    }

    /// <summary>A line of the board followed that could not be used and is not its sentence with no position in it.</summary>
    public void Refused(ReadOnlySpan<byte> line, long timestamp)
    {
        // another kind of sentence is not the board's position damaged
        if (line.StartsWith("$PANDA"u8) || line.StartsWith("$PAOGI"u8))
            _whole.Record(damaged: true, badChecksum: !ImplementGpsSentence.HasRightChecksum(line), timestamp);
    }

    /// <summary>The port closed: what was measured is another session's.</summary>
    public void Reset()
    {
        foreach (var sensor in Sensors) sensor.Reset();
    }
}
