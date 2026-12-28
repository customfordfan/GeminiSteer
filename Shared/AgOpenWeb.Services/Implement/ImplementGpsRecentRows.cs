// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// The implement GPS's rows of the last <see cref="Span"/>, each as the day's file has it, for a bug report
/// (<c>implement_gps_log.csv</c>, <see cref="ImplementGpsService.RecentCsv"/>).
///
/// <para>Their age is kept on a monotonic clock (<see cref="Environment.TickCount64"/>, given by the caller), never on
/// the time of day the rows carry: a clock set forward while the implement is heard took rows still in the five minutes
/// out of the window, and set back again it left the rows after it out of the report (Sourcery on fork #476). The time
/// of day is only the rows' own text.</para>
///
/// <para>As many rows as <see cref="Span"/> can hold of the fixes the receiver takes (<see cref="MaxRows"/>): kept to 20
/// a second, a board sending 50 filled the report with its last two minutes.</para>
///
/// <para><b>Thread.</b> No lock: the one that owns it uses it from one thread, the host loop for the service.</para>
/// </summary>
public sealed class ImplementGpsRecentRows
{
    /// <summary>How far back the rows reach: as far as a bug report's GPS log.</summary>
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(5);

    /// <summary>The most rows kept: every fix the receiver can take within <see cref="Span"/>, so a row still in it is
    /// never let go for room (Sourcery on fork #521). The receiver takes <see cref="ImplementGpsReceiver.MaxPerSecond"/> in
    /// each window of a second it counts in, a window starting at the first fix a second after the last one started, so
    /// five minutes reach into 301 windows; a row is aged by when it was made, as the host loop takes the fixes, so it
    /// also holds the fixes waiting then: the receiver's queue (<see cref="ImplementGpsReceiver.MaxQueued"/>) and those
    /// waiting for their tractor fix (<see cref="ImplementGpsTracker.HoldMs"/>, under a second until the next look).
    /// Only a guard: the rows go by their age.</summary>
    public static readonly int MaxRows = ((int)Span.TotalSeconds + 2) * ImplementGpsReceiver.MaxPerSecond
        + ImplementGpsReceiver.MaxQueued;

    private static readonly long SpanMs = (long)Span.TotalMilliseconds;
    private readonly Queue<(long Ms, string Row)> _rows = new();

    /// <summary>The rows kept now, the older ones too until the next <see cref="Add"/>.</summary>
    public int Count => _rows.Count;

    /// <summary>A row made at <paramref name="ms"/> (the monotonic clock); rows older than <see cref="Span"/> by it, and
    /// any over <see cref="MaxRows"/>, are let go.</summary>
    public void Add(long ms, string row)
    {
        _rows.Enqueue((ms, row));
        while (_rows.Count > MaxRows || ms - _rows.Peek().Ms > SpanMs) _rows.Dequeue();
    }

    /// <summary>The rows of the last <see cref="Span"/> before <paramref name="nowMs"/> under <paramref name="header"/>,
    /// a line each; null with none.</summary>
    public string? Csv(string header, long nowMs)
    {
        var sb = new StringBuilder(header).Append('\n');
        int rows = 0;
        foreach (var (ms, row) in _rows)
        {
            if (nowMs - ms > SpanMs) continue;
            sb.Append(row).Append('\n');
            rows++;
        }
        return rows == 0 ? null : sb.ToString();
    }
}
