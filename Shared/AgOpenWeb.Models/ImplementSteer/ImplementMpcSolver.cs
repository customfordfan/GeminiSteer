// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Tuning weights, horizon configuration, and physical safety constraints for <see cref="ImplementLineMpcController"/>.
/// </summary>
public sealed record ImplementMpcOptions
{
    /// <summary>Number of discrete prediction steps along the lookahead horizon (default 22).</summary>
    public int HorizonSteps { get; init; } = 22;

    /// <summary>Minimum temporal prediction horizon in seconds for trailed implements (default 3.0 s).</summary>
    public double MinHorizonSec { get; init; } = 3.0;

    /// <summary>Maximum temporal prediction horizon in seconds at very low speeds (default 8.5 s).</summary>
    public double MaxHorizonSec { get; init; } = 8.5;

    /// <summary>Minimum forward speed (m/s) required for active predictive steering (default 0.25 m/s).</summary>
    public double MinOperatingSpeedMs { get; init; } = 0.25;

    /// <summary>Number of sequential Gauss-Newton QP iterations on warm-started cycles (default 1, auto-boosted on transients).</summary>
    public int WarmSqpIterations { get; init; } = 1;

    /// <summary>Number of sequential Gauss-Newton QP iterations on cold-start acquisition (default 2).</summary>
    public int ColdSqpIterations { get; init; } = 2;

    /// <summary>Stage weight on implement working-point cross-track error (1/m^2).</summary>
    public double WorkingPointErrorWeight { get; init; } = 300.0;

    /// <summary>Terminal cost multiplier on the final horizon steps to anchor closed-loop stability.</summary>
    public double TerminalErrorMultiplier { get; init; } = 4.0;

    /// <summary>Weight on working-point lateral course velocity (damps overshoot with zero bias on side hills).</summary>
    public double WorkingPointLateralRateWeight { get; init; } = 44.0;

    /// <summary>Small nominal preference keeping tractor near the line when implement tracking allows it.</summary>
    public double TractorNominalOffsetWeight { get; init; } = 0.04;

    /// <summary>Small regularization around kinematic path curvature feedforward steering angle (1/rad^2).</summary>
    public double SteerFeedforwardRegWeight { get; init; } = 0.5;

    /// <summary>Continuous-time scaled penalty on steering rate across the horizon to prevent hunting.</summary>
    public double SteerHorizonRateWeight { get; init; } = 48.0;

    /// <summary>Rate-scaled penalty on immediate command change from previous cycle to prevent wheel chatter.</summary>
    public double ImmediateCommandSmoothnessWeight { get; init; } = 26.0;

    /// <summary>Hydraulic valve and link transport delay before a new steering command moves the wheels (seconds).</summary>
    public double ActuatorDeadTimeSec { get; init; } = 0.05;

    /// <summary>Maximum allowed hitch articulation angle (deg) before soft jackknife protection engages.</summary>
    public double MaxHitchArticulationDeg { get; init; } = 50.0;

    /// <summary>Enables bounded anti-windup offset-free disturbance integration for zero steady-state bias.</summary>
    public bool EnableOffsetFreeIntegrator { get; init; } = true;

    /// <summary>Offset-free disturbance observer integral gain (1/s).</summary>
    public double OffsetIntegratorGainPerSec { get; init; } = 0.16;

    /// <summary>Maximum magnitude (m) of the offset-free disturbance correction.</summary>
    public double MaxOffsetIntegratorM { get; init; } = 0.20;

    // Nominal slip models matching Phase 2-4 defaults (used alongside Phase 4 real-time slip residuals)
    public SlipParameters TractorSlipParams { get; init; } = SlipParameters.NominalTractorRear;
    public SlipParameters TankSlipParams { get; init; } = SlipParameters.NominalTrailingTool;
    public SlipParameters ImplementSlipParams { get; init; } = SlipParameters.NominalTrailingTool;

    /// <summary>Phase 6 blending options for 3D field map slope preview, wheel-track memory, and coverage edges.</summary>
    public MapPreviewBlendOptions MapPreviewOptions { get; init; } = new();

    /// <summary>Options for the controller's built-in live map check fallback when no external check result is supplied.</summary>
    public LiveMapCheckOptions? InternalMapCheckOptions { get; init; }

    /// <summary>Phase 9a options for implement-aware lead-in reference shaping and pass capture completion.</summary>
    public PassLeadInOptions LeadInOptions { get; init; } = new();
}

/// <summary>
/// Zero-allocation dense Quadratic Program (QP) solver for move-blocked predictive steering.
/// Solves strictly convex box-constrained QPs without heap allocations.
/// </summary>
public static class SmallDenseQpSolver
{
    /// <summary>
    /// Solves min_{lower &lt;= x &lt;= upper} 0.5 * x^T * H * x + g^T * x for symmetric positive-definite H (dim m &lt;= 12).
    /// Uses Projected Gauss-Seidel active-face identification followed by exact subspace Cholesky polish.
    /// </summary>
    public static void SolveBoxConstrained(
        int m,
        ReadOnlySpan<double> H,
        ReadOnlySpan<double> g,
        ReadOnlySpan<double> lower,
        ReadOnlySpan<double> upper,
        Span<double> x)
    {
        // Initialize feasible starting point
        for (int i = 0; i < m; i++)
        {
            x[i] = Math.Clamp(x[i], lower[i], upper[i]);
        }

        Span<int> freeIdx = stackalloc int[12];
        Span<double> subL = stackalloc double[144];
        Span<double> subRhs = stackalloc double[12];
        Span<double> subSol = stackalloc double[12];

        for (int cycle = 0; cycle < 3; cycle++)
        {
            // 1. Projected Gauss-Seidel sweeps monotonically decrease objective and identify active bounds
            for (int sweep = 0; sweep < 8; sweep++)
            {
                double maxDelta = 0.0;
                for (int i = 0; i < m; i++)
                {
                    int row = i * m;
                    double diag = H[row + i];
                    if (diag <= 1e-12) continue;

                    double gradI = g[i];
                    for (int j = 0; j < m; j++)
                    {
                        gradI += H[row + j] * x[j];
                    }

                    double candidate = Math.Clamp(x[i] - gradI / diag, lower[i], upper[i]);
                    double diff = Math.Abs(candidate - x[i]);
                    if (diff > maxDelta) maxDelta = diff;
                    x[i] = candidate;
                }

                if (maxDelta < 1e-9)
                {
                    break;
                }
            }

            // 2. Exact subspace Cholesky polish on free variables (strictly inside bounds)
            int freeCount = 0;
            for (int i = 0; i < m; i++)
            {
                if (x[i] > lower[i] + 1e-9 && x[i] < upper[i] - 1e-9)
                {
                    freeIdx[freeCount++] = i;
                }
            }

            if (freeCount > 0)
            {
                for (int a = 0; a < freeCount; a++)
                {
                    int rowOrig = freeIdx[a] * m;
                    double rhs = -g[freeIdx[a]];

                    // Subtract contributions of clamped variables
                    for (int j = 0; j < m; j++)
                    {
                        bool isClamped = x[j] <= lower[j] + 1e-9 || x[j] >= upper[j] - 1e-9;
                        if (isClamped)
                        {
                            rhs -= H[rowOrig + j] * x[j];
                        }
                    }
                    subRhs[a] = rhs;

                    for (int b = 0; b <= a; b++)
                    {
                        subL[a * freeCount + b] = H[rowOrig + freeIdx[b]];
                    }
                }

                if (TrySolveCholeskyInPlace(freeCount, subL, subRhs, subSol))
                {
                    // Check if subspace Newton step stays feasible; otherwise clip along ray
                    double alpha = 1.0;
                    for (int a = 0; a < freeCount; a++)
                    {
                        int idx = freeIdx[a];
                        double val = subSol[a];
                        double cur = x[idx];
                        double step = val - cur;
                        if (val < lower[idx] && step < -1e-12)
                        {
                            alpha = Math.Min(alpha, (lower[idx] - cur) / step);
                        }
                        else if (val > upper[idx] && step > 1e-12)
                        {
                            alpha = Math.Min(alpha, (upper[idx] - cur) / step);
                        }
                    }

                    for (int a = 0; a < freeCount; a++)
                    {
                        int idx = freeIdx[a];
                        x[idx] = Math.Clamp(x[idx] + alpha * (subSol[a] - x[idx]), lower[idx], upper[idx]);
                    }
                }
            }

            // 3. Check KKT optimality across all m variables
            bool kktSatisfied = true;
            for (int i = 0; i < m; i++)
            {
                int row = i * m;
                double grad = g[i];
                for (int j = 0; j < m; j++)
                {
                    grad += H[row + j] * x[j];
                }

                if (x[i] <= lower[i] + 1e-9)
                {
                    if (grad < -1e-6) { kktSatisfied = false; break; }
                }
                else if (x[i] >= upper[i] - 1e-9)
                {
                    if (grad > 1e-6) { kktSatisfied = false; break; }
                }
                else
                {
                    if (Math.Abs(grad) > 1e-6) { kktSatisfied = false; break; }
                }
            }

            if (kktSatisfied)
            {
                return;
            }
        }
    }

    private static bool TrySolveCholeskyInPlace(
        int n,
        Span<double> aLower,
        ReadOnlySpan<double> b,
        Span<double> x)
    {
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double sum = aLower[i * n + j];
                for (int k = 0; k < j; k++)
                {
                    sum -= aLower[i * n + k] * aLower[j * n + k];
                }

                if (i == j)
                {
                    if (sum <= 1e-12) return false;
                    aLower[i * n + i] = Math.Sqrt(sum);
                }
                else
                {
                    aLower[i * n + j] = sum / aLower[j * n + j];
                }
            }
        }

        // Forward substitution L * y = b
        for (int i = 0; i < n; i++)
        {
            double sum = b[i];
            for (int k = 0; k < i; k++)
            {
                sum -= aLower[i * n + k] * x[k];
            }
            x[i] = sum / aLower[i * n + i];
        }

        // Backward substitution L^T * x = y
        for (int i = n - 1; i >= 0; i--)
        {
            double sum = x[i];
            for (int k = i + 1; k < n; k++)
            {
                sum -= aLower[k * n + i] * x[k];
            }
            x[i] = sum / aLower[i * n + i];
        }

        return true;
    }
}
