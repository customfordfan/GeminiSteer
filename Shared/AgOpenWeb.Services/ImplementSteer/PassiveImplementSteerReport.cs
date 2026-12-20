// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text;
using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.Services.ImplementSteer;

/// <summary>
/// Formats the structured <c>Passive implement steer:</c> diagnostic block written to
/// bug report <c>system_info.txt</c> files and NMEA replay audit outputs.
///
/// <para><b>Thread:</b> Pure off-hot-path formatter. Reads an immutable snapshot produced by
/// <see cref="IPassiveImplementSteerService.GetDiagnosticsSnapshot"/> on any thread.</para>
/// </summary>
public static class PassiveImplementSteerReport
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>
    /// Builds the diagnostic block for <c>system_info.txt</c>.
    /// Returns <c>null</c> when the service is absent or passive implement steering has never been enabled or exercised.
    /// </summary>
    public static string? Build(IPassiveImplementSteerService? service)
    {
        if (service == null)
        {
            return null;
        }

        try
        {
            var diag = service.GetDiagnosticsSnapshot();
            if (!diag.Telemetry.IsEnabled &&
                diag.UpdateCycleCount == 0 &&
                diag.SolverTiming.TotalSolves == 0 &&
                diag.TotalDisengageCount == 0 &&
                diag.RollTransitionCount == 0)
            {
                return null;
            }

            return FormatSnapshot(diag);
        }
        catch (Exception ex)
        {
            return "Passive implement steer: report failed (" + ex.Message + ")\n";
        }
    }

    /// <summary>
    /// Formats a captured <see cref="PassiveImplementSteerDiagnostics"/> snapshot using
    /// <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    public static string FormatSnapshot(PassiveImplementSteerDiagnostics diag)
    {
        ArgumentNullException.ThrowIfNull(diag);

        var t = diag.Telemetry;
        var st = diag.SolverTiming;
        var allRes = diag.AllWorkingPointResiduals;
        var passRes = diag.OnPassWorkingPointResiduals;
        var sb = new StringBuilder(1024);

        sb.AppendLine("Passive implement steer:");
        sb.AppendLine(Ci, $"  Status: {(t.IsEnabled ? "enabled" : "disabled")}, linkage {t.LinkageType}, pairing {(string.IsNullOrWhiteSpace(t.ActivePairingKey) ? "-" : t.ActivePairingKey)}");

        string remote = string.IsNullOrWhiteSpace(diag.ReceiverRemoteAddress) ? string.Empty : $", remote {diag.ReceiverRemoteAddress}";
        string fixAgeStr = t.ImplementFixAgeSec >= 0.0 ? $"{t.ImplementFixAgeSec:F2} s" : "none";
        sb.AppendLine(Ci, $"  Receiver: source {t.ReceiverSourceMode}, port {t.ReceiverPort}, {(t.ReceiverConnected ? "connected" : "disconnected")}, fixQ {t.ImplementFixQuality}, rate {t.ImplementFixRateHz:F1} Hz, fixAge {fixAgeStr}{remote}");

        sb.AppendLine(Ci, $"  Estimator: health {t.HealthStatus}, valid {(t.EstimatorValid ? "yes" : "no")}, mode {diag.ActiveMode}, phase {t.AcquisitionPhase}, leadInOffset {t.LeadInReferenceOffsetM:F3} m");
        sb.AppendLine(Ci, $"  Kinematics: wpErr {t.WorkingPointErrorM:F3} m, tractorXte {t.TractorCrossTrackM:F3} m, steer {t.CommandedSteerAngleDeg:F2} deg, j1 {t.HitchJointAngleDeg:F1} deg, j2 {t.SecondHitchJointAngleDeg:F1} deg, crab {t.CrabAngleDeg:F1} deg, tongueRes {t.TongueResidualM:F3} m");
        sb.AppendLine(Ci, $"  Slip & learning: tractorSlip {t.TractorSlipDeg:F2} deg, implSlip {t.ImplementSlipDeg:F2} deg, eta {t.SteeringEfficiencyEta:F3}, learnedEta {t.LearnedSteeringEta:F3}, gate {t.TrustGateStatus}, windows {t.LearnedWindows}, dist {t.LearnedDistanceM:F1} m, implTrust {t.ImplementLearnedTrust:F2}, tractorTrust {t.TractorLearnedTrust:F2}");
        bool hasImGp = diag.ImplementGpDiagnostics is { } imGp && (imGp.TrainingSampleCount > 0 || imGp.RegimeCellCount > 0 || imGp.IsReady);
        bool hasTrGp = diag.TractorGpDiagnostics is { } trGp && (trGp.TrainingSampleCount > 0 || trGp.RegimeCellCount > 0 || trGp.IsReady);
        if (hasImGp || hasTrGp)
        {
            var im = diag.ImplementGpDiagnostics.GetValueOrDefault();
            var tr = diag.TractorGpDiagnostics.GetValueOrDefault();
            sb.AppendLine(Ci, $"  Sparse GP: impl(ready={(im.IsReady ? "yes" : "no")}, active={(im.HasAnyActiveRegime ? "yes" : "no")}, gate={im.LastGateWeight:F2}, skill={im.LastLocalSkillScore:F2}, cells={im.ActiveRegimeCellCount}/{im.RegimeCellCount}, M={im.InducingPointCount}) tractor(ready={(tr.IsReady ? "yes" : "no")}, active={(tr.HasAnyActiveRegime ? "yes" : "no")}, gate={tr.LastGateWeight:F2}, skill={tr.LastLocalSkillScore:F2}, cells={tr.ActiveRegimeCellCount}/{tr.RegimeCellCount}, M={tr.InducingPointCount})");
        }
        sb.AppendLine(Ci, $"  Terrain & roll: rollSource {t.ActiveRollSource}, borrowedWarn {(t.BorrowedRollWarningActive ? "yes" : "no")}, dedicatedCfg {(diag.HasDedicatedImplementRollConfigured ? "yes" : "no")}, mapHealth {t.MapHealthStatus}, cells {t.TerrainCoveredCells}, healed {t.TerrainHealedStamps}");
        sb.AppendLine(Ci, $"  Roll cycles: total {diag.UpdateCycleCount}, sensor {diag.CyclesRollSensor}, borrowed {diag.CyclesRollBorrowed}, none {diag.CyclesRollNone}, transitions {diag.RollTransitionCount}");
        sb.AppendLine(Ci, $"  Solver timing: solves {st.TotalSolves} (line {st.LineSolves}, turn {st.TurnSolves}, contour {st.ContourSolves}, rec {st.RecordedPathSolves}), mean {st.MeanSolveTimeMs:F3} ms, p50 {st.P50SolveTimeMs:F3} ms, p95 {st.P95SolveTimeMs:F3} ms, max {st.MaxSolveTimeMs:F3} ms, over2ms {st.Over2MsCount}, maxIter {st.MaxSqpIterations}");
        sb.AppendLine(Ci, $"  WP residual (all): n {allRes.SampleCount}, rms {allRes.RmsM:F4} m, meanAbs {allRes.MeanAbsM:F4} m, p50 {allRes.P50AbsM:F4} m, p95 {allRes.P95AbsM:F4} m, maxAbs {allRes.MaxAbsM:F4} m");
        sb.AppendLine(Ci, $"  WP residual (pass): n {passRes.SampleCount}, rms {passRes.RmsM:F4} m, meanAbs {passRes.MeanAbsM:F4} m, p50 {passRes.P50AbsM:F4} m, p95 {passRes.P95AbsM:F4} m, maxAbs {passRes.MaxAbsM:F4} m");
        sb.AppendLine(Ci, $"  Disengages: total {diag.TotalDisengageCount}, lastReason {(string.IsNullOrWhiteSpace(t.LastDisengageReason) ? "-" : t.LastDisengageReason)}");

        if (diag.RecentRollTransitions.Count > 0)
        {
            sb.AppendLine(Ci, $"  Roll transitions (oldest first, last {diag.RecentRollTransitions.Count}):");
            foreach (var tr in diag.RecentRollTransitions)
            {
                string trAge = tr.ImplementFixAgeSec >= 0.0 ? $"{tr.ImplementFixAgeSec:F2} s" : "none";
                sb.AppendLine(Ci, $"    t={tr.UtcEpochMs} ms  {tr.FromSource} -> {tr.ToSource} (health={tr.HealthStatus}, fixAge={trAge})");
            }
        }

        if (diag.RecentDisengages.Count > 0)
        {
            sb.AppendLine(Ci, $"  Disengage events (oldest first, last {diag.RecentDisengages.Count}):");
            foreach (var ev in diag.RecentDisengages)
            {
                string evAge = ev.ImplementFixAgeSec >= 0.0 ? $"{ev.ImplementFixAgeSec:F2} s" : "none";
                sb.AppendLine(Ci, $"    t={ev.UtcEpochMs} ms  [{ev.Mode}] {ev.Reason} (health={ev.HealthStatus}, roll={ev.RollSource}, wpErr={ev.WorkingPointErrorM:F3} m, j1={ev.HitchJointAngleDeg:F1} deg, j2={ev.SecondHitchJointAngleDeg:F1} deg, fixAge={evAge})");
            }
        }

        return sb.ToString();
    }
}
