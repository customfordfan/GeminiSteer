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
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Profile;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Storage;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.ImplementSteer;

/// <summary>
/// A single datagram parsed from a <c>Tools/nmea-capture.py</c> capture file.
/// </summary>
public readonly record struct NmeaCaptureDatagram(
    double Seconds,
    string Source,
    int? DestinationPort,
    byte[] Bytes,
    bool IsBinary,
    int LineIndex);

/// <summary>
/// Options controlling an offline <see cref="PassiveSteerNmeaReplayAnalyzer"/> run.
/// </summary>
public sealed class PassiveSteerReplayOptions
{
    public Action<ConfigurationStore>? ConfigureRig { get; init; }
    public TrackModel? Track { get; init; }
    public int PassNumber { get; init; }
    public double NudgeOffset { get; init; }
    public IReadOnlyList<Vec3>? RecordedRoute { get; init; }
    public bool ContourMode { get; init; }
    public Boundary? Boundary { get; init; }
    public IReadOnlyList<Vec3>? HeadlandLine { get; init; }
    public bool HeadlandEnabled { get; init; }
    public bool YouTurnEnabled { get; init; }
    public int UTurnSkipRows { get; init; }
    public double HeadlandCalculatedWidth { get; init; }
    public double HeadlandDistance { get; init; }
    public IReadOnlyList<List<Vec3>>? ContourSeedStrips { get; init; }
    public Action<GpsPipelineService, ConfigurationStore>? ConfigurePipeline { get; init; }
    public ITerrainSurface? TerrainSurface { get; init; }
    public LocalPlane? LocalPlane { get; init; }
    public bool EngageAutoSteer { get; init; } = true;
    public bool ReEngageAfterDisengage { get; init; }
    public int WarmupTractorCyclesBeforeEngage { get; init; }
    public bool SimulatorMode { get; init; } = true;
    public int? ImplementDestinationPort { get; init; } = 2222;
    public string? ImplementSourcePrefix { get; init; }
    public Func<NmeaCaptureDatagram, bool>? IsImplementDatagram { get; init; }
    public Action<int, GpsCycleResult, ConfigurationStore, GpsPipelineService>? OnCycleCompleted { get; init; }
}

/// <summary>
/// Per-tractor-cycle telemetry recorded during an offline NMEA replay.
/// </summary>
public readonly record struct PassiveSteerReplayCycleRecord(
    int CycleIndex,
    double CaptureSeconds,
    int FixQuality,
    bool IsAutoSteerEngaged,
    bool AutoSteerDisengagedThisCycle,
    string? DisengageReason,
    bool HasGuidance,
    double CommandedSteerAngleDeg,
    double WorkingPointErrorM,
    double TractorCrossTrackM,
    double HitchJointAngleDeg,
    double SecondHitchJointAngleDeg,
    ImplementRollSource ActiveRollSource,
    EstimatorHealthStatus HealthStatus,
    PassAcquisitionPhase AcquisitionPhase,
    double SolveTimeMs,
    string? StatusMessage);

/// <summary>
/// Audit record emitted for every disengage observed during an offline NMEA replay.
/// </summary>
public readonly record struct PassiveSteerDisengageAuditEntry(
    int CycleIndex,
    double CaptureSeconds,
    string Reason,
    bool HasClearReason,
    bool LoggedByPassiveSteer,
    bool LoggedByPipeline,
    EstimatorHealthStatus HealthStatus,
    ImplementRollSource RollSource,
    double WorkingPointErrorM);

/// <summary>
/// Complete deterministic audit report produced by <see cref="PassiveSteerNmeaReplayAnalyzer"/>.
/// </summary>
public sealed record PassiveSteerReplayReport(
    int TotalDatagrams,
    int TractorDatagrams,
    int ImplementDatagrams,
    int BinaryDatagramsSkipped,
    int TractorCycles,
    int TractorFallbackCalls,
    IReadOnlyList<PassiveSteerReplayCycleRecord> Cycles,
    IReadOnlyList<PassiveSteerDisengageAuditEntry> Disengages,
    int UnexplainedDisengageCount,
    IReadOnlyList<PassiveSteerRollTransition> RollTransitions,
    PassiveSteerSolverTimingStats SolverTiming,
    PassiveSteerResidualStats AllWorkingPointResiduals,
    PassiveSteerResidualStats OnPassWorkingPointResiduals,
    PassiveImplementSteerDiagnostics ServiceDiagnostics,
    string SystemInfoDiagnosticBlock,
    IReadOnlyList<string> CapturedLogs)
{
    public string FormatAuditSummary()
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);
        sb.AppendLine("Passive Implement Steer NMEA Replay Audit:");
        sb.AppendLine(ci, $"  Datagrams: total {TotalDatagrams}, tractor {TractorDatagrams}, implement {ImplementDatagrams}, binarySkipped {BinaryDatagramsSkipped}");
        sb.AppendLine(ci, $"  Cycles: {TractorCycles}, tractorFallbackCalls {TractorFallbackCalls}");
        sb.AppendLine(ci, $"  Disengages: total {Disengages.Count}, unexplained {UnexplainedDisengageCount}");
        sb.AppendLine(ci, $"  Roll transitions: {RollTransitions.Count}");
        sb.AppendLine(ci, $"  Solver timing: solves {SolverTiming.TotalSolves}, mean {SolverTiming.MeanSolveTimeMs:F3} ms, p50 {SolverTiming.P50SolveTimeMs:F3} ms, p95 {SolverTiming.P95SolveTimeMs:F3} ms, max {SolverTiming.MaxSolveTimeMs:F3} ms, over2ms {SolverTiming.Over2MsCount}");
        sb.AppendLine(ci, $"  WP residual (all): n {AllWorkingPointResiduals.SampleCount}, rms {AllWorkingPointResiduals.RmsM:F4} m, meanAbs {AllWorkingPointResiduals.MeanAbsM:F4} m, p50 {AllWorkingPointResiduals.P50AbsM:F4} m, p95 {AllWorkingPointResiduals.P95AbsM:F4} m, maxAbs {AllWorkingPointResiduals.MaxAbsM:F4} m");
        sb.AppendLine(ci, $"  WP residual (pass): n {OnPassWorkingPointResiduals.SampleCount}, rms {OnPassWorkingPointResiduals.RmsM:F4} m, meanAbs {OnPassWorkingPointResiduals.MeanAbsM:F4} m, p50 {OnPassWorkingPointResiduals.P50AbsM:F4} m, p95 {OnPassWorkingPointResiduals.P95AbsM:F4} m, maxAbs {OnPassWorkingPointResiduals.MaxAbsM:F4} m");
        if (Disengages.Count > 0)
        {
            sb.AppendLine("  Disengage audit:");
            foreach (var d in Disengages)
            {
                sb.AppendLine(ci, $"    cycle {d.CycleIndex} (t={d.CaptureSeconds:F3} s): {d.Reason} [clear={d.HasClearReason}, loggedPS={d.LoggedByPassiveSteer}, loggedPipe={d.LoggedByPipeline}, health={d.HealthStatus}, roll={d.RollSource}, wpErr={d.WorkingPointErrorM:F3} m]");
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Deterministic offline analyzer that replays <c>Tools/nmea-capture.py</c> datagrams through the
/// real <see cref="AutoSteerService"/>, <see cref="ImplementReceiverService"/>,
/// <see cref="PassiveImplementSteerService"/>, and <see cref="GpsPipelineService"/> stack
/// without opening UDP sockets or touching global singleton stores.
///
/// <para><b>Thread:</b> Synchronous single-threaded offline replay harness. Every invocation creates
/// isolated per-run service instances with no static shared state.</para>
/// </summary>
public static class PassiveSteerNmeaReplayAnalyzer
{
    private readonly record struct TaggedDatagram(NmeaCaptureDatagram Datagram, bool IsImplement, int OrderIndex);

    /// <summary>
    /// Reads a <c>Tools/nmea-capture.py</c> capture file from disk.
    /// </summary>
    public static List<NmeaCaptureDatagram> ReadCaptureFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ReadCaptureLines(File.ReadLines(path));
    }

    /// <summary>
    /// Parses lines in <c>Tools/nmea-capture.py</c> format (<c>seconds\tsource\tpayload</c>),
    /// supporting optional <c>ip:srcPort-&gt;dstPort</c> destination-port tags and <c>other N bytes ...</c> binary lines.
    /// </summary>
    public static List<NmeaCaptureDatagram> ReadCaptureLines(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var datagrams = new List<NmeaCaptureDatagram>();
        int lineIndex = 0;
        foreach (var rawLine in lines)
        {
            int currentIdx = lineIndex++;
            if (string.IsNullOrEmpty(rawLine) || rawLine[0] == '#')
            {
                continue;
            }

            var line = rawLine.TrimEnd('\r');
            var parts = line.Split('\t', 3);
            if (parts.Length < 3)
            {
                continue;
            }

            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            {
                continue;
            }

            var (source, destPort) = ParseSourceField(parts[1]);
            string payload = parts[2];

            if (payload.StartsWith("other ", StringComparison.Ordinal))
            {
                int bytesIdx = payload.IndexOf("bytes ", StringComparison.Ordinal);
                byte[] bytes = Array.Empty<byte>();
                if (bytesIdx >= 0)
                {
                    var hexTokens = payload[(bytesIdx + 6)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    bytes = new byte[hexTokens.Length];
                    for (int i = 0; i < hexTokens.Length; i++)
                    {
                        byte.TryParse(hexTokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]);
                    }
                }
                datagrams.Add(new NmeaCaptureDatagram(seconds, source, destPort, bytes, IsBinary: true, currentIdx));
            }
            else
            {
                datagrams.Add(new NmeaCaptureDatagram(seconds, source, destPort, UnescapePayload(payload), IsBinary: false, currentIdx));
            }
        }

        return datagrams;
    }

    /// <summary>
    /// Replays a single merged capture containing tractor and/or implement datagrams.
    /// Datagrams are classified using <see cref="PassiveSteerReplayOptions.IsImplementDatagram"/>,
    /// <see cref="PassiveSteerReplayOptions.ImplementDestinationPort"/>, or
    /// <see cref="PassiveSteerReplayOptions.ImplementSourcePrefix"/>.
    /// </summary>
    public static PassiveSteerReplayReport ReplayMergedCapture(
        IReadOnlyList<NmeaCaptureDatagram> datagrams,
        PassiveSteerReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(datagrams);
        ArgumentNullException.ThrowIfNull(options);

        var tagged = new List<TaggedDatagram>(datagrams.Count);
        for (int i = 0; i < datagrams.Count; i++)
        {
            var d = datagrams[i];
            tagged.Add(new TaggedDatagram(d, ClassifyIsImplement(in d, options), i));
        }

        return ExecuteReplay(tagged, options);
    }

    /// <summary>
    /// Replays separate tractor and implement captures merged chronologically by timestamp.
    /// On equal timestamps (within 1e-9 s), implement datagrams are ordered BEFORE tractor datagrams
    /// so both fixes for the same epoch arrive in the same GPS cycle deterministically.
    /// </summary>
    public static PassiveSteerReplayReport ReplayDualCaptures(
        IReadOnlyList<NmeaCaptureDatagram> tractorDatagrams,
        IReadOnlyList<NmeaCaptureDatagram> implementDatagrams,
        PassiveSteerReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(tractorDatagrams);
        ArgumentNullException.ThrowIfNull(implementDatagrams);
        ArgumentNullException.ThrowIfNull(options);

        var tagged = new List<TaggedDatagram>(tractorDatagrams.Count + implementDatagrams.Count);
        for (int i = 0; i < tractorDatagrams.Count; i++)
        {
            tagged.Add(new TaggedDatagram(tractorDatagrams[i], IsImplement: false, OrderIndex: i));
        }
        for (int i = 0; i < implementDatagrams.Count; i++)
        {
            tagged.Add(new TaggedDatagram(implementDatagrams[i], IsImplement: true, OrderIndex: i));
        }

        tagged.Sort(static (a, b) =>
        {
            double dt = a.Datagram.Seconds - b.Datagram.Seconds;
            if (Math.Abs(dt) > 1e-9)
            {
                return dt < 0.0 ? -1 : 1;
            }
            if (a.IsImplement != b.IsImplement)
            {
                return a.IsImplement ? -1 : 1;
            }
            int lineCmp = a.Datagram.LineIndex.CompareTo(b.Datagram.LineIndex);
            return lineCmp != 0 ? lineCmp : a.OrderIndex.CompareTo(b.OrderIndex);
        });

        return ExecuteReplay(tagged, options);
    }

    /// <summary>
    /// Compares two replay reports for deterministic equivalence across every non-wall-clock output field.
    /// </summary>
    public static bool CompareDeterministicOutputs(
        PassiveSteerReplayReport a,
        PassiveSteerReplayReport b,
        out string? firstDiff)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (a.TotalDatagrams != b.TotalDatagrams) { firstDiff = $"TotalDatagrams: {a.TotalDatagrams} vs {b.TotalDatagrams}"; return false; }
        if (a.TractorDatagrams != b.TractorDatagrams) { firstDiff = $"TractorDatagrams: {a.TractorDatagrams} vs {b.TractorDatagrams}"; return false; }
        if (a.ImplementDatagrams != b.ImplementDatagrams) { firstDiff = $"ImplementDatagrams: {a.ImplementDatagrams} vs {b.ImplementDatagrams}"; return false; }
        if (a.BinaryDatagramsSkipped != b.BinaryDatagramsSkipped) { firstDiff = $"BinaryDatagramsSkipped: {a.BinaryDatagramsSkipped} vs {b.BinaryDatagramsSkipped}"; return false; }
        if (a.TractorCycles != b.TractorCycles) { firstDiff = $"TractorCycles: {a.TractorCycles} vs {b.TractorCycles}"; return false; }
        if (a.TractorFallbackCalls != b.TractorFallbackCalls) { firstDiff = $"TractorFallbackCalls: {a.TractorFallbackCalls} vs {b.TractorFallbackCalls}"; return false; }
        if (a.UnexplainedDisengageCount != b.UnexplainedDisengageCount) { firstDiff = $"UnexplainedDisengageCount: {a.UnexplainedDisengageCount} vs {b.UnexplainedDisengageCount}"; return false; }
        if (a.Cycles.Count != b.Cycles.Count) { firstDiff = $"Cycles.Count: {a.Cycles.Count} vs {b.Cycles.Count}"; return false; }

        for (int i = 0; i < a.Cycles.Count; i++)
        {
            var ca = a.Cycles[i];
            var cb = b.Cycles[i];
            // Compare every field except SolveTimeMs (wall-clock measurement)
            var caNorm = ca with { SolveTimeMs = 0.0 };
            var cbNorm = cb with { SolveTimeMs = 0.0 };
            if (caNorm != cbNorm)
            {
                firstDiff = $"Cycle[{i}]: {caNorm} vs {cbNorm}";
                return false;
            }
        }

        if (a.Disengages.Count != b.Disengages.Count) { firstDiff = $"Disengages.Count: {a.Disengages.Count} vs {b.Disengages.Count}"; return false; }
        for (int i = 0; i < a.Disengages.Count; i++)
        {
            if (a.Disengages[i] != b.Disengages[i])
            {
                firstDiff = $"Disengage[{i}]: {a.Disengages[i]} vs {b.Disengages[i]}";
                return false;
            }
        }

        if (a.RollTransitions.Count != b.RollTransitions.Count) { firstDiff = $"RollTransitions.Count: {a.RollTransitions.Count} vs {b.RollTransitions.Count}"; return false; }
        for (int i = 0; i < a.RollTransitions.Count; i++)
        {
            var ta = a.RollTransitions[i];
            var tb = b.RollTransitions[i];
            if (ta.FromSource != tb.FromSource || ta.ToSource != tb.ToSource || ta.HealthStatus != tb.HealthStatus)
            {
                firstDiff = $"RollTransition[{i}]: {ta} vs {tb}";
                return false;
            }
        }

        if (a.AllWorkingPointResiduals != b.AllWorkingPointResiduals)
        {
            firstDiff = $"AllWorkingPointResiduals: {a.AllWorkingPointResiduals} vs {b.AllWorkingPointResiduals}";
            return false;
        }
        if (a.OnPassWorkingPointResiduals != b.OnPassWorkingPointResiduals)
        {
            firstDiff = $"OnPassWorkingPointResiduals: {a.OnPassWorkingPointResiduals} vs {b.OnPassWorkingPointResiduals}";
            return false;
        }

        firstDiff = null;
        return true;
    }

    private static PassiveSteerReplayReport ExecuteReplay(
        IReadOnlyList<TaggedDatagram> datagrams,
        PassiveSteerReplayOptions options)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Replay_" + Guid.NewGuid().ToString("N"));
        string vehDir = Path.Combine(tempRoot, "Vehicles");
        string toolDir = Path.Combine(tempRoot, "Tools");
        string pairDir = Path.Combine(tempRoot, "ImplementSteerPairings");
        Directory.CreateDirectory(vehDir);
        Directory.CreateDirectory(toolDir);
        Directory.CreateDirectory(pairDir);

        var logStore = new List<string>();
        var psLogger = new CapturingLogger<PassiveImplementSteerService>(logStore, "PS");
        var pipeLogger = new CapturingLogger<GpsPipelineService>(logStore, "PIPE");

        try
        {
            var store = new ConfigurationStore();
            options.ConfigureRig?.Invoke(store);

            var vehicleProfiles = new ReplayVehicleProfileService(vehDir);
            var toolProfiles = new ReplayToolProfileService(toolDir);
            var pairingProfiles = new ImplementPairingProfileService(pairDir);
            var settingsSvc = new InMemorySettingsService(Path.Combine(tempRoot, "appsettings.json"), tempRoot);
            var configService = new ConfigurationService(vehicleProfiles, toolProfiles, settingsSvc, store, pairingProfiles);
            var fieldService = new FieldService();

            var gpsService = new GpsService();
            gpsService.Start();

            var udpStub = new NullUdpService();
            var spyGuidance = new SpyTrackGuidanceService();
            var toolPosition = new ToolPositionService(store);
            var coverage = new CoverageMapService(store);
            var sectionControl = new SectionControlService(toolPosition, coverage, store);
            var autoSteer = new AutoSteerService(spyGuidance, udpStub, gpsService, store);
            autoSteer.SetToolPositionService(toolPosition);
            autoSteer.Start();

            using var implRx = new ImplementReceiverService(store, NullLogger<ImplementReceiverService>.Instance);
            using var passiveSteer = new PassiveImplementSteerService(store, configService, fieldService, implRx, autoSteer, psLogger);
            if (options.TerrainSurface != null)
            {
                passiveSteer.SetTerrainSurface(options.TerrainSurface);
            }

            var youTurnCreation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), store);
            var youTurnSm = new YouTurnStateMachine(
                youTurnCreation,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, store),
                NullLogger<YouTurnStateMachine>.Instance,
                store);

            var pipeline = new GpsPipelineService(
                gpsService,
                toolPosition,
                spyGuidance,
                sectionControl,
                coverage,
                autoSteer,
                new YouTurnGuidanceService(),
                youTurnSm,
                new NullAudioService(),
                new PipelineIntents(),
                new GpsHeadingFusionService(store),
                pipeLogger,
                store,
                new PositionEstimator(),
                turnPlanner: null,
                passiveImplementSteerService: passiveSteer);

            double currentCaptureSec = 0.0;
            pipeline.NowMs = () => (long)Math.Round(currentCaptureSec * 1000.0);
            pipeline.SetSimulatorEnabled(options.SimulatorMode);
            pipeline.SynchronousMode = true;

            if (options.LocalPlane != null)
            {
                pipeline.SetLocalPlane(options.LocalPlane);
            }
            if (options.Track != null)
            {
                pipeline.SetActiveTrack(options.Track, options.PassNumber, options.NudgeOffset);
            }
            if (options.RecordedRoute is { Count: >= 2 } route)
            {
                pipeline.SetRecordedPathGuidance(null, route, 0);
            }
            if (options.ContourMode)
            {
                pipeline.SetContourMode(true);
            }
            if (options.Boundary != null || options.ContourMode || options.ContourSeedStrips != null)
            {
                pipeline.SetHasActiveField(true);
            }
            if (options.Boundary != null)
            {
                pipeline.SetBoundary(options.Boundary);
            }
            if (options.HeadlandLine is { Count: >= 3 })
            {
                pipeline.SetHeadlandLine(options.HeadlandLine);
            }
            if (options.HeadlandEnabled)
            {
                pipeline.SetHeadlandOn(true);
            }
            if (options.YouTurnEnabled)
            {
                pipeline.SetYouTurnConfig(options.UTurnSkipRows, false, options.HeadlandCalculatedWidth, options.HeadlandDistance);
                pipeline.SetYouTurnEnabled(true);
            }
            if (options.ContourSeedStrips is { Count: > 0 })
            {
                pipeline.LoadContours(options.ContourSeedStrips);
            }
            options.ConfigurePipeline?.Invoke(pipeline, store);

            var cycles = new List<PassiveSteerReplayCycleRecord>();
            var disengages = new List<PassiveSteerDisengageAuditEntry>();
            var allAbsRes = new List<double>();
            var passAbsRes = new List<double>();
            var solveTimesMs = new List<double>();

            int cycleIndex = 0;
            bool engageApplied = false;
            int logMarkBeforeCycle = 0;

            pipeline.CycleCompleted += result =>
            {
                var tel = passiveSteer.GetTelemetrySnapshot();
                var mpc = passiveSteer.LastMpcResult;
                bool disengaged = result.AutoSteerDisengagedThisCycle;
                string? reason = result.DisengageReason;

                var record = new PassiveSteerReplayCycleRecord(
                    CycleIndex: cycleIndex,
                    CaptureSeconds: currentCaptureSec,
                    FixQuality: result.FixQuality,
                    IsAutoSteerEngaged: result.IsAutoSteerEngaged,
                    AutoSteerDisengagedThisCycle: disengaged,
                    DisengageReason: reason,
                    HasGuidance: result.Guidance?.HasGuidance ?? false,
                    CommandedSteerAngleDeg: tel.CommandedSteerAngleDeg,
                    WorkingPointErrorM: tel.WorkingPointErrorM,
                    TractorCrossTrackM: tel.TractorCrossTrackM,
                    HitchJointAngleDeg: tel.HitchJointAngleDeg,
                    SecondHitchJointAngleDeg: tel.SecondHitchJointAngleDeg,
                    ActiveRollSource: tel.ActiveRollSource,
                    HealthStatus: tel.HealthStatus,
                    AcquisitionPhase: tel.AcquisitionPhase,
                    SolveTimeMs: mpc.SolveTimeMs,
                    StatusMessage: result.StatusMessage);
                cycles.Add(record);

                if (result.Guidance?.HasGuidance == true && mpc.IsValid)
                {
                    if (double.IsFinite(mpc.SolveTimeMs))
                    {
                        solveTimesMs.Add(mpc.SolveTimeMs);
                    }
                    if (double.IsFinite(mpc.CurrentWorkingPointErrorM))
                    {
                        double absErr = Math.Abs(mpc.CurrentWorkingPointErrorM);
                        allAbsRes.Add(absErr);
                        if (mpc.AcquisitionPhase == PassAcquisitionPhase.OnPass)
                        {
                            passAbsRes.Add(absErr);
                        }
                    }
                }

                if (disengaged)
                {
                    bool hasClear = !string.IsNullOrWhiteSpace(reason);
                    bool loggedPs = false;
                    bool loggedPipe = false;
                    for (int li = logMarkBeforeCycle; li < logStore.Count; li++)
                    {
                        var line = logStore[li];
                        if (line.Contains("[PassiveImplementSteer]", StringComparison.Ordinal) &&
                            (!hasClear || line.Contains(reason!, StringComparison.Ordinal)))
                        {
                            loggedPs = true;
                        }
                        if (line.Contains("[AutoSteer]", StringComparison.Ordinal) &&
                            (!hasClear || line.Contains(reason!, StringComparison.Ordinal)))
                        {
                            loggedPipe = true;
                        }
                    }

                    disengages.Add(new PassiveSteerDisengageAuditEntry(
                        CycleIndex: cycleIndex,
                        CaptureSeconds: currentCaptureSec,
                        Reason: reason ?? string.Empty,
                        HasClearReason: hasClear,
                        LoggedByPassiveSteer: loggedPs,
                        LoggedByPipeline: loggedPipe,
                        HealthStatus: tel.HealthStatus,
                        RollSource: tel.ActiveRollSource,
                        WorkingPointErrorM: tel.WorkingPointErrorM));

                    if (options.ReEngageAfterDisengage && options.EngageAutoSteer)
                    {
                        engageApplied = false;
                    }
                }

                options.OnCycleCompleted?.Invoke(cycleIndex, result, store, pipeline);
                cycleIndex++;
                logMarkBeforeCycle = logStore.Count;
            };

            pipeline.Start();

            int tractorDatagrams = 0;
            int implementDatagrams = 0;
            int binarySkipped = 0;

            for (int i = 0; i < datagrams.Count; i++)
            {
                var td = datagrams[i];
                var d = td.Datagram;
                if (d.IsBinary || !NmeaLineSplitter.IsTextDatagram(d.Bytes))
                {
                    binarySkipped++;
                    continue;
                }

                currentCaptureSec = d.Seconds;

                if (td.IsImplement)
                {
                    implementDatagrams++;
                    implRx.ProcessGpsDatagram(d.Bytes, GpsSource.Gps2);
                }
                else
                {
                    if (options.EngageAutoSteer && !engageApplied && cycleIndex >= options.WarmupTractorCyclesBeforeEngage)
                    {
                        autoSteer.Engage();
                        pipeline.SetAutoSteerEngaged(true);
                        engageApplied = true;
                    }

                    tractorDatagrams++;
                    logMarkBeforeCycle = logStore.Count;
                    autoSteer.ProcessGpsDatagram(d.Bytes, GpsSource.ModulePort);
                }
            }

            var serviceDiag = passiveSteer.GetDiagnosticsSnapshot();
            string diagBlock = PassiveImplementSteerReport.Build(passiveSteer) ?? string.Empty;

            pipeline.Stop();
            autoSteer.Stop();
            gpsService.Stop();

            int unexplained = 0;
            for (int i = 0; i < disengages.Count; i++)
            {
                var ev = disengages[i];
                if (!ev.HasClearReason || (!ev.LoggedByPassiveSteer && !ev.LoggedByPipeline))
                {
                    unexplained++;
                }
            }

            var allResStats = ComputeExactResidualStats(allAbsRes);
            var passResStats = ComputeExactResidualStats(passAbsRes);
            var solverTiming = ComputeExactSolverTiming(serviceDiag.SolverTiming, solveTimesMs);

            return new PassiveSteerReplayReport(
                TotalDatagrams: datagrams.Count,
                TractorDatagrams: tractorDatagrams,
                ImplementDatagrams: implementDatagrams,
                BinaryDatagramsSkipped: binarySkipped,
                TractorCycles: cycleIndex,
                TractorFallbackCalls: spyGuidance.CallCount,
                Cycles: cycles,
                Disengages: disengages,
                UnexplainedDisengageCount: unexplained,
                RollTransitions: serviceDiag.RecentRollTransitions,
                SolverTiming: solverTiming,
                AllWorkingPointResiduals: allResStats,
                OnPassWorkingPointResiduals: passResStats,
                ServiceDiagnostics: serviceDiag,
                SystemInfoDiagnosticBlock: diagBlock,
                CapturedLogs: logStore);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    private static bool ClassifyIsImplement(in NmeaCaptureDatagram d, PassiveSteerReplayOptions options)
    {
        if (options.IsImplementDatagram != null)
        {
            return options.IsImplementDatagram(d);
        }
        if (d.DestinationPort.HasValue && options.ImplementDestinationPort.HasValue)
        {
            return d.DestinationPort.Value == options.ImplementDestinationPort.Value;
        }
        if (!string.IsNullOrEmpty(options.ImplementSourcePrefix))
        {
            return d.Source.StartsWith(options.ImplementSourcePrefix, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static (string Source, int? DestPort) ParseSourceField(string rawSource)
    {
        int arrow = rawSource.IndexOf("->", StringComparison.Ordinal);
        if (arrow < 0)
        {
            return (rawSource, null);
        }

        string src = rawSource[..arrow];
        if (int.TryParse(rawSource[(arrow + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
        {
            return (src, port);
        }
        return (src, null);
    }

    private static byte[] UnescapePayload(string text)
    {
        var bytes = new List<byte>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '\\' || i + 1 >= text.Length)
            {
                bytes.Add((byte)c);
                continue;
            }

            char e = text[++i];
            switch (e)
            {
                case 'r': bytes.Add(13); break;
                case 'n': bytes.Add(10); break;
                case 't': bytes.Add(9); break;
                case '\\': bytes.Add((byte)'\\'); break;
                case 'x' when i + 2 < text.Length:
                    bytes.Add(byte.Parse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    i += 2;
                    break;
                default:
                    bytes.Add((byte)'\\');
                    bytes.Add((byte)e);
                    break;
            }
        }

        return bytes.ToArray();
    }

    private static PassiveSteerResidualStats ComputeExactResidualStats(List<double> absErrors)
    {
        int n = absErrors.Count;
        if (n == 0)
        {
            return new PassiveSteerResidualStats(0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }

        double sumAbs = 0.0;
        double sumSq = 0.0;
        for (int i = 0; i < n; i++)
        {
            double e = absErrors[i];
            sumAbs += e;
            sumSq += e * e;
        }

        absErrors.Sort();
        double p50 = PercentileSorted(absErrors, 0.50);
        double p95 = PercentileSorted(absErrors, 0.95);
        return new PassiveSteerResidualStats(n, Math.Sqrt(sumSq / n), sumAbs / n, p50, p95, absErrors[^1]);
    }

    private static PassiveSteerSolverTimingStats ComputeExactSolverTiming(
        PassiveSteerSolverTimingStats serviceTiming,
        List<double> solveTimesMs)
    {
        int n = solveTimesMs.Count;
        if (n == 0)
        {
            return serviceTiming;
        }

        double sum = 0.0;
        long over2 = 0;
        for (int i = 0; i < n; i++)
        {
            double ms = solveTimesMs[i];
            sum += ms;
            if (ms > 2.0) over2++;
        }

        solveTimesMs.Sort();
        return serviceTiming with
        {
            MeanSolveTimeMs = sum / n,
            P50SolveTimeMs = PercentileSorted(solveTimesMs, 0.50),
            P95SolveTimeMs = PercentileSorted(solveTimesMs, 0.95),
            MaxSolveTimeMs = solveTimesMs[^1],
            Over2MsCount = over2
        };
    }

    private static double PercentileSorted(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0) return 0.0;
        int idx = Math.Clamp((int)Math.Ceiling(sorted.Count * percentile) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _logs;
        private readonly string _tag;

        public CapturingLogger(List<string> logs, string tag)
        {
            _logs = logs;
            _tag = tag;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var msg = formatter(state, exception);
            lock (_logs)
            {
                _logs.Add($"[{_tag}:{logLevel}] {msg}");
            }
        }
    }

    private sealed class SpyTrackGuidanceService : ITrackGuidanceService
    {
        private readonly TrackGuidanceService _inner = new();
        public int CallCount { get; private set; }

        public TrackGuidanceOutput CalculateGuidance(TrackGuidanceInput input)
        {
            CallCount++;
            return _inner.CalculateGuidance(input);
        }
    }

    private sealed class ReplayVehicleProfileService : VehicleProfileService
    {
        public ReplayVehicleProfileService(string dir) : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class ReplayToolProfileService : ToolProfileService
    {
        public ReplayToolProfileService(string dir) : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly string _path;
        public AppSettings Settings { get; }
        public LoadOutcome LastLoadStatus => LoadOutcome.Ok;
        public DateTime? RecoveredBackupTime => null;
        public event EventHandler<AppSettings>? SettingsLoaded { add { } remove { } }
        public event EventHandler<AppSettings>? SettingsSaved { add { } remove { } }

        public InMemorySettingsService(string path, string rootDir)
        {
            _path = path;
            Settings = new AppSettings { FieldsDirectory = Path.Combine(rootDir, "Fields") };
        }

        public bool Load() => true;
        public bool Save() => true;
        public void ResetToDefaults() { }
        public string GetSettingsFilePath() => _path;
    }

    private sealed class NullAudioService : IAudioService
    {
        public bool IsEnabled { get; set; }
        public void Play(SoundEffect sound) { }
    }

    private sealed class NullUdpService : IUdpCommunicationService
    {
        public event EventHandler<UdpDataReceivedEventArgs>? DataReceived { add { } remove { } }
        public event EventHandler<ModuleConnectionEventArgs>? ModuleConnectionChanged { add { } remove { } }
        public bool IsConnected => false;
        public string? LocalIPAddress => "127.0.0.1";
        public IReadOnlyList<string> GetLocalIpAddresses() => Array.Empty<string>();
        public Task StartAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void SendToModules(byte[] data) { }
        public void SendToLoopback(byte[] data) { }
        public void SendGpsDataToLoopback(byte[] data) { }
        public void SendHelloPacket() { }
        public bool IsModuleHelloOk(ModuleType moduleType) => false;
        public bool IsModuleDataOk(ModuleType moduleType) => false;
        public string? GetModuleIpAddress(ModuleType moduleType) => null;
        public string? GetModuleSubnet() => null;
        public string? GetScanReplySubnet() => null;
        public string? GetActiveModuleSubnet() => null;
        public System.Net.IPAddress? GetGpsSourceAddress(double maxAgeSeconds = 10) => null;
        public void ScanModules() { }
        public void SetModuleSubnet(byte octet1, byte octet2, byte octet3) { }
        public IReadOnlyList<AgOpenWeb.Models.State.SecondLink> GetSecondLinks() => Array.Empty<AgOpenWeb.Models.State.SecondLink>();
    }
}
