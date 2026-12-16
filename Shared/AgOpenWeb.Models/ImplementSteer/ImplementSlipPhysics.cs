// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Physical parameters governing side-slip for tractor rear axle or towed implement bodies.
/// Slip formula (Cariou et al. 2010):
/// beta = k_g * sin(gamma_cross) + k_c * v^2 * kappa + k_p * sin(gamma_grade) * sin(gamma_cross) + bias
/// </summary>
public sealed record SlipParameters
{
    /// <summary>Gravity side-hill slip coefficient (rad per unit sin cross-slope).</summary>
    public double Kg { get; init; } = 0.35;

    /// <summary>Centrifugal / curvature lateral pull coefficient (s^2 / m).</summary>
    public double Kc { get; init; } = 0.015;

    /// <summary>Downhill push interaction coefficient (amplifies side-hill slip when descending).</summary>
    public double Kp { get; init; } = 0.40;

    /// <summary>Hidden soil bias / draft asymmetry (radians).</summary>
    public double SoilBias { get; init; } = 0.0;

    /// <summary>
    /// Tire and opener lateral stiffness factor (1.0 = nominal firm soil; &lt; 1.0 = loose/sandy soil, higher slip).
    /// </summary>
    public double SoilStiffness { get; init; } = 1.0;

    /// <summary>
    /// Default nominal parameters for a trailing implement in loam soil.
    /// </summary>
    public static readonly SlipParameters NominalTrailingTool = new()
    {
        Kg = 0.35,
        Kc = 0.015,
        Kp = 0.40,
        SoilBias = 0.0,
        SoilStiffness = 1.0
    };

    /// <summary>
    /// Default nominal parameters for tractor rear axle crabbing in loam soil.
    /// Tractor rear axle has greater vertical weight and dual/wide tires, so sideslip is lower.
    /// </summary>
    public static readonly SlipParameters NominalTractorRear = new()
    {
        Kg = 0.18,
        Kc = 0.008,
        Kp = 0.20,
        SoilBias = 0.0,
        SoilStiffness = 1.0
    };

    /// <summary>
    /// Parameters for loose sandy ground (lower stiffness, higher slip).
    /// </summary>
    public static readonly SlipParameters SandyGround = new()
    {
        Kg = 0.55,
        Kc = 0.025,
        Kp = 0.60,
        SoilBias = 0.0,
        SoilStiffness = 0.65
    };
}

/// <summary>
/// Allocation-free effective slip coefficients (stiffness already folded into <c>Kg</c>, <c>Kc</c>, <c>Kp</c>).
/// Matches the linear physics basis:
/// <c>beta = Kg * sin(gamma_cross) + Kc * (-v^2 * kappa) + Kp * max(0, -sin(gamma_grade)) * sin(gamma_cross) + SoilBias</c>.
/// </summary>
public readonly record struct SlipCoefficients(
    double Kg,
    double Kc,
    double Kp,
    double SoilBias)
{
    public static readonly SlipCoefficients NominalTrailingTool = new(0.35, 0.015, 0.40, 0.0);
    public static readonly SlipCoefficients NominalTractorRear = new(0.18, 0.008, 0.20, 0.0);

    public static SlipCoefficients FromParameters(SlipParameters @params)
    {
        ArgumentNullException.ThrowIfNull(@params);
        double invStiffness = 1.0 / Math.Max(0.1, @params.SoilStiffness);
        return new SlipCoefficients(
            @params.Kg * invStiffness,
            @params.Kc * invStiffness,
            @params.Kp * invStiffness,
            @params.SoilBias);
    }

    public SlipParameters ToParameters() => new()
    {
        Kg = Kg,
        Kc = Kc,
        Kp = Kp,
        SoilBias = SoilBias,
        SoilStiffness = 1.0
    };

    public static SlipCoefficients Lerp(in SlipCoefficients a, in SlipCoefficients b, double t)
    {
        double w = Math.Clamp(t, 0.0, 1.0);
        double oneMinusW = 1.0 - w;
        return new SlipCoefficients(
            oneMinusW * a.Kg + w * b.Kg,
            oneMinusW * a.Kc + w * b.Kc,
            oneMinusW * a.Kp + w * b.Kp,
            oneMinusW * a.SoilBias + w * b.SoilBias);
    }
}

/// <summary>
/// Linear physics basis vector <c>phi = [sin(gamma_cross), -v^2 * kappa, max(0, -sin(gamma_grade))*sin(gamma_cross), 1]</c>
/// for real-time slip prediction and online Bayesian regression.
/// </summary>
public readonly record struct SlipBasisFeatures(
    double SinCross,
    double NegSpeedSqCurvature,
    double DownhillCrossPush,
    double BiasUnit);

/// <summary>
/// Pure physics calculator for implement and tractor sideslip and steering efficiency.
/// </summary>
public static class ImplementSlipPhysics
{
    private const double MaxPhysicalSlipRad = 0.785398;

    /// <summary>
    /// Computes the linear slip basis vector <c>phi</c> from local slopes, forward speed, and path curvature.
    /// </summary>
    public static SlipBasisFeatures ComputeBasisFeatures(
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature)
    {
        double sinCross = Math.Sin(crossSlopeRad);
        double negSpeedSqCurv = -(speedMs * speedMs) * curvature;
        double sinGrade = Math.Sin(gradeRad);
        double downhillPush = sinGrade < 0.0 ? (-sinGrade) * sinCross : 0.0;
        return new SlipBasisFeatures(sinCross, negSpeedSqCurv, downhillPush, 1.0);
    }

    /// <summary>
    /// Evaluates the unclamped linear slip angle <c>theta^T * phi</c> in radians.
    /// </summary>
    public static double EvaluateUnclamped(in SlipCoefficients coeffs, in SlipBasisFeatures features)
    {
        return coeffs.Kg * features.SinCross +
               coeffs.Kc * features.NegSpeedSqCurvature +
               coeffs.Kp * features.DownhillCrossPush +
               coeffs.SoilBias * features.BiasUnit;
    }

    /// <summary>
    /// Calculates the lateral sideslip angle beta (in radians) from effective <see cref="SlipCoefficients"/>,
    /// clamped to +/- 45 degrees (+/- 0.785398 rad). Zero allocations.
    /// </summary>
    public static double CalculateSlipAngle(
        in SlipCoefficients coeffs,
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature)
    {
        var features = ComputeBasisFeatures(crossSlopeRad, gradeRad, speedMs, curvature);
        return Math.Clamp(EvaluateUnclamped(in coeffs, in features), -MaxPhysicalSlipRad, MaxPhysicalSlipRad);
    }

    /// <summary>
    /// Calculates the lateral sideslip angle beta (in radians) from ground slopes, curvature, speed, and slip coefficients.
    /// Positive beta corresponds to sliding to the right (downhill on positive cross slope).
    /// </summary>
    /// <param name="params">Slip coefficients.</param>
    /// <param name="crossSlopeRad">Ground cross slope (+ falling right).</param>
    /// <param name="gradeRad">Ground longitudinal grade (+ climbing uphill, - downhill).</param>
    /// <param name="speedMs">Forward travel speed in m/s.</param>
    /// <param name="curvature">Signed path curvature kappa in 1/m (+ right curve, - left curve).</param>
    /// <returns>Sideslip angle beta in radians.</returns>
    public static double CalculateSlipAngle(
        SlipParameters @params,
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature)
    {
        double stiffness = Math.Max(0.1, @params.SoilStiffness);

        // 1. Gravity side slope pull: pulls down the slope (+ right)
        double sinCross = Math.Sin(crossSlopeRad);
        double gravitySlip = (@params.Kg / stiffness) * sinCross;

        // 2. Curvature centrifugal lateral pull:
        // In a right curve (curvature > 0), centrifugal force acts leftward (-), pulling the implement outward.
        // In a left curve (curvature < 0), centrifugal force acts rightward (+).
        double curveSlip = -(@params.Kc / stiffness) * (speedMs * speedMs) * curvature;

        // 3. Downhill push interaction:
        // When traveling downhill (gradeRad < 0), forward weight transfer / hitch thrust amplifies
        // downhill side sliding.
        double sinGrade = Math.Sin(gradeRad);
        // If sinGrade < 0 (downhill), -sinGrade > 0: adds to gravity slide in direction of sinCross
        double downhillPush = 0.0;
        if (sinGrade < 0.0)
        {
            downhillPush = (@params.Kp / stiffness) * (-sinGrade) * sinCross;
        }

        // 4. Hidden soil bias (constant offset / draft asymmetry)
        double bias = @params.SoilBias;

        double totalSlip = gravitySlip + curveSlip + downhillPush + bias;

        // Physical clamping: sideslip angle cannot exceed +/- 45 degrees (+/- 0.785 rad) in realistic field operations
        return Math.Clamp(totalSlip, -MaxPhysicalSlipRad, MaxPhysicalSlipRad);
    }

    /// <summary>
    /// Calculates tractor steering slip ratio eta = r_measured / (v * tan(delta) / L).
    /// Returns 1.0 on solid ground, &lt; 1.0 on loose ground / sand (e.g. 0.8 for 20% less turn).
    /// </summary>
    /// <param name="measuredYawRateRadS">Actual tractor yaw rate in rad/s.</param>
    /// <param name="speedMs">Vehicle speed in m/s.</param>
    /// <param name="wheelAngleRad">Actual front wheel angle in radians.</param>
    /// <param name="wheelbaseM">Wheelbase in meters.</param>
    /// <returns>Steering efficiency ratio eta (clamped to [0.1, 1.5]).</returns>
    public static double CalculateSteeringEfficiency(
        double measuredYawRateRadS,
        double speedMs,
        double wheelAngleRad,
        double wheelbaseM)
    {
        if (speedMs < 0.5 || Math.Abs(wheelbaseM) < 0.1) return 1.0;

        double kinematicYawRate = (speedMs / wheelbaseM) * Math.Tan(wheelAngleRad);
        if (Math.Abs(kinematicYawRate) < 0.026) // ~1.5 deg/s threshold from plan
        {
            return 1.0; // below measurable threshold; hold nominal
        }

        double eta = measuredYawRateRadS / kinematicYawRate;
        return Math.Clamp(eta, 0.1, 1.5);
    }
}
