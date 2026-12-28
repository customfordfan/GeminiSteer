// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.State;

namespace AgOpenWeb.Services.Logging;

/// <summary>
/// Ring buffer that records GPS cycle data for debugging.
/// Captures position, heading, guidance, YouTurn state every cycle.
/// Included in debug dump for comparing real-app behavior to test scenarios.
/// </summary>
public sealed class GpsDataRecorder
{
    private static readonly Lazy<GpsDataRecorder> _instance = new(() => new GpsDataRecorder());
    public static GpsDataRecorder Instance => _instance.Value;

    private readonly GpsRecord[] _buffer;
    private int _writeIndex;
    private int _count;
    private long _total; // every record made, never reset: where the day's file reads on from (fork only)
    private readonly object _lock = new();

    /// <summary>How long a dump's log reaches back. It was 60 s, and dumps taken a minute or two after a
    /// problem held only the aftermath (#156).</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(5);

    /// <summary>Records held: <see cref="Kept"/> at the fastest source there is, the simulator's fix every
    /// 33 ms (9,091). It was 3,000, five minutes of a 10 Hz receiver, and a dump made on the simulator held
    /// 99 seconds. A receiver's 10 Hz fills a third of it; the export leaves out what is older than
    /// <see cref="Kept"/>, so its dump is the five minutes it was.</summary>
    public const int BufferSize = 9200;

    /// <summary>
    /// Last captured TurnPath, retained for the debug-dump sidecar. Cleared
    /// to <c>null</c> when a turn completes or the field closes. Replaces
    /// the legacy "we drop the in-flight path on completion" assumption
    /// with explicit retention for one bug-report cycle so the operator
    /// can capture a dump immediately after a drive-over without losing
    /// the path that caused it.
    /// </summary>
    private IReadOnlyList<Vec3>? _lastTurnPath;

    /// <summary>The clock a record is timed by; a test's own, to feed minutes of fixes at once.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    public GpsDataRecorder()
    {
        _buffer = new GpsRecord[BufferSize];
    }

    /// <summary>
    /// Record one GPS cycle result. Called from ApplyGpsCycleResult on the UI thread.
    /// </summary>
    public void Record(GpsCycleResult result)
    {
        // Goal point comes off the Guidance snapshot. It's (0,0) on cycles
        // where guidance didn't publish — the recorder treats those as
        // "no goal this cycle" (CSV columns blank) so the trace is
        // unambiguous about which cycles had a real lookahead carrot.
        var goal = result.Guidance?.GoalPoint;
        bool goalPublished = goal.HasValue
            && (goal.Value.Easting != 0 || goal.Value.Northing != 0);

        // Capture the most-recent non-null TurnPath. Retained for the
        // dump sidecar so a forensic replay has the exact production
        // geometry that produced the failure window.
        if (result.YouTurn?.TurnPath is { Count: > 0 } tp)
            _lastTurnPath = tp;

        var record = new GpsRecord
        {
            Timestamp = UtcNow(),
            Easting = result.Easting,
            Northing = result.Northing,
            Heading = result.Heading,
            Speed = result.Speed,
            FixQuality = result.FixQuality,
            RollDegrees = result.RollDegrees,
            ToolEasting = result.ToolEasting,
            ToolNorthing = result.ToolNorthing,
            ToolHeadingRad = result.ToolHeadingRadians,
            SteerAngle = result.Guidance?.SteerAngle ?? 0,
            CrossTrackError = result.Guidance?.CrossTrackError ?? 0,
            HasGuidance = result.Guidance?.HasGuidance ?? false,
            HowManyPathsAway = result.Guidance?.HowManyPathsAway ?? 0,
            IsAutoSteerEngaged = result.IsAutoSteerEngaged,
            YouTurnTriggered = result.YouTurn?.IsTriggered ?? false,
            YouTurnExecuting = result.YouTurn?.IsExecuting ?? false,
            IsTurnLeft = result.YouTurn?.IsTurnLeft ?? false,
            HeadlandDistance = result.HeadlandProximityDistance,
            GoalEasting = goalPublished ? goal!.Value.Easting : (double?)null,
            GoalNorthing = goalPublished ? goal!.Value.Northing : (double?)null,
            PathAnchorA = result.Guidance?.PathAnchorA ?? 0,
            PathAnchorB = result.Guidance?.PathAnchorB ?? 0,
            TurnPathPointCount = result.Guidance?.TurnPathPointCount ?? 0,
            AntiTangentGuardFired = result.Guidance?.AntiTangentGuardFired ?? false,
            SentenceType = result.SentenceType,
            SentenceHeading = result.SentenceHeading,
            ImuValid = result.ImuValid,
            IsReverse = result.IsReverse,
            IsDualHeadingMissing = result.IsDualHeadingMissing,
            DifferentialAge = result.DifferentialAge,
            Satellites = result.SatelliteCount,
            Hdop = result.Hdop,
            RtkHoldM = result.RtkHoldM,
        };

        lock (_lock)
        {
            _buffer[_writeIndex] = record;
            _writeIndex = (_writeIndex + 1) % BufferSize;
            if (_count < BufferSize) _count++;
            _total++;
        }
    }

    /// <summary>Every record made so far, the ones no longer kept too: a reader that keeps the number it read on to
    /// (<see cref="CopySince"/>) gets each record once (fork only).</summary>
    public long Total { get { lock (_lock) return _total; } }

    /// <summary>
    /// The records made after the first <paramref name="from"/> (a <see cref="Total"/> read before), oldest first, into
    /// <paramref name="into"/> as far as it holds; how many were copied. <paramref name="next"/> is the number to read
    /// on from; <paramref name="lost"/> the records made since <paramref name="from"/> that the ring no longer holds (it
    /// keeps the last <see cref="BufferSize"/>). Copied under the lock <see cref="Record"/> takes, into the caller's own
    /// array: nothing is made. For the whole day's file (<c>DayLogService</c>, fork only).
    /// </summary>
    internal int CopySince(long from, GpsRecord[] into, out long next, out long lost)
    {
        lock (_lock)
        {
            long oldest = _total - _count;              // the number of the oldest record kept
            long start = Math.Max(from, oldest);
            lost = start - from;
            int n = (int)Math.Min(_total - start, into.Length);
            int first = (_count < BufferSize ? 0 : _writeIndex) + (int)(start - oldest);
            for (int i = 0; i < n; i++)
                into[i] = _buffer[(first + i) % BufferSize];
            next = start + n;
            return n;
        }
    }

    /// <summary>The columns of <c>gps_data_log.csv</c>, its first line (without the line's end); the whole day's file has
    /// the same (fork only).</summary>
    internal const string Header =
        "timestamp,easting,northing,heading,speed,fix,roll," +
        "tool_e,tool_n,tool_h_rad,steer_angle,xte,has_guidance,paths_away," +
        "autosteer,yt_triggered,yt_executing,headland_dist," +
        "goal_e,goal_n,goal_dist,forward_dot," +
        "A,B,ptCount,is_turn_left,anti_tangent_guard_fired," +
        // Heading inputs (#157): sentence type, its heading field before fusion (dual
        // heading on PAOGI, IMU heading on PANDA), and the fusion's verdicts.
        "sentence,sentence_heading,imu_valid,reverse,dual_missing," +
        // Age of the RTK corrections as the receiver reports it (GGA field 13), seconds.
        "diff_age," +
        // Fork only: the satellites and HDOP the receiver reports, and how far the RTK hold keeps the position off the
        // receiver's (0 not held, RtkLossHold): a receiver that keeps RTK fixed for minutes on old corrections (an
        // UM982 with a 600 s RTK timeout) still shows fix 4 under trees (Renato, 7 Dec 2026).
        "sats,hdop,rtk_hold_m";

    /// <summary>One record as a row of <see cref="Header"/>, without the line's end: the dump's rows and the day's file
    /// write the same. Numbers are formatted into the builder, nothing allocated (the day's file writes every row).</summary>
    internal static void AppendRow(StringBuilder sb, in GpsRecord r)
    {
        var ci = CultureInfo.InvariantCulture;
        sb.Append(ci, $"{r.Timestamp:HH:mm:ss.fff}"); sb.Append(',');
        sb.Append(ci, $"{r.Easting:F3}"); sb.Append(',');
        sb.Append(ci, $"{r.Northing:F3}"); sb.Append(',');
        sb.Append(ci, $"{r.Heading:F2}"); sb.Append(',');
        sb.Append(ci, $"{r.Speed:F2}"); sb.Append(',');
        sb.Append(ci, $"{r.FixQuality}"); sb.Append(',');
        sb.Append(ci, $"{r.RollDegrees:F2}"); sb.Append(',');
        sb.Append(ci, $"{r.ToolEasting:F3}"); sb.Append(',');
        sb.Append(ci, $"{r.ToolNorthing:F3}"); sb.Append(',');
        sb.Append(ci, $"{r.ToolHeadingRad:F4}"); sb.Append(',');
        sb.Append(ci, $"{r.SteerAngle:F3}"); sb.Append(',');
        sb.Append(ci, $"{r.CrossTrackError:F4}"); sb.Append(',');
        sb.Append(r.HasGuidance ? "1" : "0"); sb.Append(',');
        // Whole numbers too: a negative pass (a pass left of the line) is written with the current culture's minus
        // sign by Append(int), which in some languages is not '-' (fork only; official develop the same).
        sb.Append(ci, $"{r.HowManyPathsAway}"); sb.Append(',');
        sb.Append(r.IsAutoSteerEngaged ? "1" : "0"); sb.Append(',');
        sb.Append(r.YouTurnTriggered ? "1" : "0"); sb.Append(',');
        sb.Append(r.YouTurnExecuting ? "1" : "0"); sb.Append(',');
        if (r.HeadlandDistance is { } headland) sb.Append(ci, $"{headland:F2}"); sb.Append(',');

        // Goal-trajectory columns. Blank when no goal was published.
        if (r.GoalEasting.HasValue && r.GoalNorthing.HasValue)
        {
            double gE = r.GoalEasting.Value;
            double gN = r.GoalNorthing.Value;
            double dx = gE - r.Easting;
            double dy = gN - r.Northing;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            double headingRad = r.Heading * Math.PI / 180.0;
            double forwardDot = dx * Math.Sin(headingRad) + dy * Math.Cos(headingRad);

            sb.Append(ci, $"{gE:F3}"); sb.Append(',');
            sb.Append(ci, $"{gN:F3}"); sb.Append(',');
            sb.Append(ci, $"{dist:F3}"); sb.Append(',');
            sb.Append(ci, $"{forwardDot:F3}"); sb.Append(',');
        }
        else
        {
            sb.Append(",,,,");
        }

        // Path-anchor / direction / guard diagnostic columns.
        sb.Append(ci, $"{r.PathAnchorA}"); sb.Append(',');
        sb.Append(ci, $"{r.PathAnchorB}"); sb.Append(',');
        sb.Append(ci, $"{r.TurnPathPointCount}"); sb.Append(',');
        sb.Append(r.IsTurnLeft ? "1" : "0"); sb.Append(',');
        sb.Append(r.AntiTangentGuardFired ? "1" : "0"); sb.Append(',');
        sb.Append(r.SentenceType switch
        {
            GpsSentenceType.Panda => "PANDA",
            GpsSentenceType.Paogi => "PAOGI",
            GpsSentenceType.Ksxt => "KSXT",
            GpsSentenceType.NmeaEpoch => "EPOCH",
            GpsSentenceType.Inspvax => "INSPVAX",
            GpsSentenceType.Simulator => "SIM",
            _ => "",
        }); sb.Append(',');
        sb.Append(ci, $"{r.SentenceHeading:F2}"); sb.Append(',');
        sb.Append(r.ImuValid ? "1" : "0"); sb.Append(',');
        sb.Append(r.IsReverse ? "1" : "0"); sb.Append(',');
        sb.Append(r.IsDualHeadingMissing ? "1" : "0"); sb.Append(',');
        sb.Append(ci, $"{r.DifferentialAge:F1}"); sb.Append(',');
        // Empty where the sentence does not carry it, not 0 as if the receiver had said so: KSXT has no HDOP, INSPVAX
        // neither satellites nor HDOP (the parser sets them to 0).
        if (r.SentenceType != GpsSentenceType.Inspvax) sb.Append(ci, $"{r.Satellites}");
        sb.Append(',');
        if (r.SentenceType is not (GpsSentenceType.Inspvax or GpsSentenceType.Ksxt)) sb.Append(ci, $"{r.Hdop:F2}");
        sb.Append(',');
        sb.Append(ci, $"{r.RtkHoldM:F3}");
    }

    /// <summary>
    /// The last <see cref="Kept"/> of what was recorded, as CSV, for the debug dump.
    /// </summary>
    public string ExportCsv()
    {
        GpsRecord[] snapshot;
        int count, start;

        lock (_lock)
        {
            count = _count;
            start = count < BufferSize ? 0 : _writeIndex;
            // Oldest first: the ones from before the time kept are left out.
            if (count > 0)
            {
                var from = _buffer[(start + count - 1) % BufferSize].Timestamp - Kept;
                while (count > 0 && _buffer[start % BufferSize].Timestamp < from) { start++; count--; }
            }
            snapshot = new GpsRecord[count];
            for (int i = 0; i < count; i++)
                snapshot[i] = _buffer[(start + i) % BufferSize];
        }

        var sb = new StringBuilder();
        sb.AppendLine(Header);
        foreach (var r in snapshot)
        {
            AppendRow(sb, r);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Return the most-recently observed non-null TurnPath, or <c>null</c>
    /// if none has been seen since the recorder cleared. Consumed by
    /// <c>DebugDumpService</c> to attach <c>turn_path.json</c> as a
    /// forensic sidecar.
    /// </summary>
    public IReadOnlyList<Vec3>? GetLastTurnPath()
    {
        lock (_lock) return _lastTurnPath;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _writeIndex = 0;
            _count = 0;
            _lastTurnPath = null;
        }
    }

    public int Count { get { lock (_lock) return _count; } }

    internal struct GpsRecord
    {
        public DateTime Timestamp;
        public double Easting, Northing, Heading, Speed;
        public int FixQuality;
        public double RollDegrees;
        public double ToolEasting, ToolNorthing, ToolHeadingRad;
        public double SteerAngle, CrossTrackError;
        public bool HasGuidance;
        public int HowManyPathsAway;
        public bool IsAutoSteerEngaged;
        public bool YouTurnTriggered, YouTurnExecuting, IsTurnLeft;
        public double? HeadlandDistance;
        public double? GoalEasting, GoalNorthing;
        public int PathAnchorA, PathAnchorB, TurnPathPointCount;
        public bool AntiTangentGuardFired;
        public GpsSentenceType SentenceType;
        public double SentenceHeading;
        public bool ImuValid, IsReverse, IsDualHeadingMissing;
        public double DifferentialAge;
        public int Satellites;
        public double Hdop, RtkHoldM;
    }
}
