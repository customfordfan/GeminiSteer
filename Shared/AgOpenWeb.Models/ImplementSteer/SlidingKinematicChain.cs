// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Dimensions and physical properties of vehicle and implement chain.
/// </summary>
public sealed record KinematicChainConfig
{
    public ImplementLinkageType LinkageType { get; init; } = ImplementLinkageType.Trailing;

    // Vehicle dimensions (m)
    public double Wheelbase { get; init; } = 2.88;
    public double TractorHitchLength { get; init; } = 1.10; // rear axle to tractor hitch pin
    public double FrontHitchLength { get; init; } = 2.50;   // rear axle to front hitch
    public double TractorAntennaPivot { get; init; } = 1.00; // antenna ahead of rear axle
    public double TractorAntennaOffset { get; init; } = 0.0;
    public double TractorAntennaHeight { get; init; } = 3.10;
    public double MaxSteerAngleDeg { get; init; } = 40.0;
    public double SteerRateLimitDegS { get; init; } = 45.0;
    public double SteerLagSeconds { get; init; } = 0.10;

    // Implement dimensions (m)
    public double ImplementHitchLength { get; init; } = 3.50; // hitch pin to implement axle (b)
    public double ToolToPivot { get; init; } = 0.50;          // implement axle to working line (+ behind)
    public double ImplementOffset { get; init; } = 0.0;       // lateral offset (+ right)
    public double WorkingWidth { get; init; } = 8.0;

    // Implement antenna
    public double ImplementAntennaBehindAxle { get; init; } = 0.0;
    public double ImplementAntennaOffset { get; init; } = 0.0;
    public double ImplementAntennaHeight { get; init; } = 2.00;

    // Tow-Between-Tractor (TBT) Tank dimensions (m)
    public double TankHitchLength { get; init; } = 2.50; // hitch pin to tank axle
    public double TankRearHitch { get; init; } = 1.20;   // tank axle to rear hitch pin
}

/// <summary>
/// Instantaneous pose and state of the sliding vehicle and implement chain.
/// </summary>
public struct KinematicChainState
{
    // Tractor rear axle
    public double TractorE;
    public double TractorN;
    public double TractorHeadingRad;
    public double SteerAngleDeg;

    // TBT Tank (if applicable)
    public double TankHeadingRad;
    public double TankAxleE;
    public double TankAxleN;

    // Implement
    public double ImplementHeadingRad;
    public double ImplementAxleE;
    public double ImplementAxleN;

    // Working point
    public double WorkingPointE;
    public double WorkingPointN;
    public double WorkingPointHeadingRad;

    // Live slip angles and steering efficiency
    public double TractorRearSlipRad;
    public double TankSlipRad;
    public double ImplementSlipRad;
    public double SteeringEfficiencyEta;

    // Actual rates
    public double TractorYawRateRadS;
    public double ImplementYawRateRadS;
    public double GroundSpeedMs;
}

/// <summary>
/// Simulates tractor and implement motion with tire/opener side forces, gravity, downhill push,
/// loose ground steering slip, and hidden soil bias.
/// Fully pure, zero-allocation per step.
/// </summary>
public class SlidingKinematicChain
{
    private readonly KinematicChainConfig _config;

    public SlipParameters TractorSlipParams { get; set; } = SlipParameters.NominalTractorRear;
    public SlipParameters ImplementSlipParams { get; set; } = SlipParameters.NominalTrailingTool;
    public SlipParameters TankSlipParams { get; set; } = SlipParameters.NominalTrailingTool;

    /// <summary>Steering slip efficiency eta (1.0 = normal, 0.8 = 20% understeer on sand).</summary>
    public double SteeringEfficiencyEta { get; set; } = 1.0;

    /// <summary>
    /// Optional nonlinear tractor rear sideslip residual (rad) for simulator tests:
    /// <c>(crossSlopeRad, gradeRad, speedMs, curvature) =&gt; deltaBetaRad</c>.
    /// </summary>
    public Func<double, double, double, double, double>? TractorNonlinearSlipResidualRad { get; set; }

    /// <summary>
    /// Optional nonlinear implement sideslip residual (rad) for simulator tests:
    /// <c>(crossSlopeRad, gradeRad, speedMs, curvature) =&gt; deltaBetaRad</c>.
    /// </summary>
    public Func<double, double, double, double, double>? ImplementNonlinearSlipResidualRad { get; set; }

    public KinematicChainState State;

    public SlidingKinematicChain(KinematicChainConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// Places the entire kinematic chain at the specified tractor location and heading,
    /// aligning all joints straight behind (or in front of) the tractor.
    /// </summary>
    public void Reset(double tractorE, double tractorN, double headingRad)
    {
        headingRad = NormalizeAngle(headingRad);
        State = new KinematicChainState
        {
            TractorE = tractorE,
            TractorN = tractorN,
            TractorHeadingRad = headingRad,
            SteerAngleDeg = 0.0,
            SteeringEfficiencyEta = SteeringEfficiencyEta,
            GroundSpeedMs = 0.0
        };

        double sinH = Math.Sin(headingRad);
        double cosH = Math.Cos(headingRad);

        switch (_config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
            {
                State.ImplementHeadingRad = headingRad;
                State.WorkingPointHeadingRad = headingRad;
                State.WorkingPointE = tractorE + sinH * _config.FrontHitchLength + cosH * _config.ImplementOffset;
                State.WorkingPointN = tractorN + cosH * _config.FrontHitchLength - sinH * _config.ImplementOffset;
                State.ImplementAxleE = State.WorkingPointE;
                State.ImplementAxleN = State.WorkingPointN;
                break;
            }
            case ImplementLinkageType.RearMounted:
            {
                State.ImplementHeadingRad = headingRad;
                State.WorkingPointHeadingRad = headingRad;
                State.WorkingPointE = tractorE - sinH * _config.TractorHitchLength + cosH * _config.ImplementOffset;
                State.WorkingPointN = tractorN - cosH * _config.TractorHitchLength - sinH * _config.ImplementOffset;
                State.ImplementAxleE = State.WorkingPointE;
                State.ImplementAxleN = State.WorkingPointN;
                break;
            }
            case ImplementLinkageType.Trailing:
            {
                State.ImplementHeadingRad = headingRad;
                State.WorkingPointHeadingRad = headingRad;
                double hitchE = tractorE - sinH * _config.TractorHitchLength;
                double hitchN = tractorN - cosH * _config.TractorHitchLength;
                State.ImplementAxleE = hitchE - sinH * _config.ImplementHitchLength;
                State.ImplementAxleN = hitchN - cosH * _config.ImplementHitchLength;
                State.WorkingPointE = State.ImplementAxleE - sinH * _config.ToolToPivot + cosH * _config.ImplementOffset;
                State.WorkingPointN = State.ImplementAxleN - cosH * _config.ToolToPivot - sinH * _config.ImplementOffset;
                break;
            }
            case ImplementLinkageType.TowBetweenTractor:
            {
                State.TankHeadingRad = headingRad;
                State.ImplementHeadingRad = headingRad;
                State.WorkingPointHeadingRad = headingRad;
                double hitch1E = tractorE - sinH * _config.TractorHitchLength;
                double hitch1N = tractorN - cosH * _config.TractorHitchLength;
                State.TankAxleE = hitch1E - sinH * _config.TankHitchLength;
                State.TankAxleN = hitch1N - cosH * _config.TankHitchLength;

                double hitch2E = State.TankAxleE - sinH * _config.TankRearHitch;
                double hitch2N = State.TankAxleN - cosH * _config.TankRearHitch;
                State.ImplementAxleE = hitch2E - sinH * _config.ImplementHitchLength;
                State.ImplementAxleN = hitch2N - cosH * _config.ImplementHitchLength;
                State.WorkingPointE = State.ImplementAxleE - sinH * _config.ToolToPivot + cosH * _config.ImplementOffset;
                State.WorkingPointN = State.ImplementAxleN - cosH * _config.ToolToPivot - sinH * _config.ImplementOffset;
                break;
            }
        }
    }

    /// <summary>
    /// Advances the kinematic chain forward by dt seconds under commanded steering angle and speed,
    /// given the ground slope conditions at the vehicle and implement positions.
    /// </summary>
    public void Step(
        double dt,
        double commandedSteerAngleDeg,
        double speedMs,
        GroundSlope tractorSlope,
        GroundSlope implementSlope,
        GroundSlope? tankSlope = null)
    {
        if (dt <= 1e-6) return;

        State.GroundSpeedMs = speedMs;
        State.SteeringEfficiencyEta = SteeringEfficiencyEta;

        // Sub-stepping for numerical integration accuracy and stability
        const int subSteps = 10;
        double subDt = dt / subSteps;

        double maxSteerCmd = Math.Clamp(commandedSteerAngleDeg, -_config.MaxSteerAngleDeg, _config.MaxSteerAngleDeg);

        for (int i = 0; i < subSteps; i++)
        {
            // 1. Steering actuator dynamics: slew rate and first-order lag
            double deltaDiff = maxSteerCmd - State.SteerAngleDeg;
            double wantStep = deltaDiff * Math.Min(1.0, subDt / Math.Max(0.001, _config.SteerLagSeconds));
            double maxStep = _config.SteerRateLimitDegS * subDt;
            State.SteerAngleDeg += Math.Clamp(wantStep, -maxStep, maxStep);

            double deltaRad = State.SteerAngleDeg * (Math.PI / 180.0);

            // 2. Tractor yaw rate with steering efficiency eta
            // dot_theta = eta * (v * tan(delta) / L)
            double kinematicTurnRate = (speedMs / _config.Wheelbase) * Math.Tan(deltaRad);
            double tractorYawRate = SteeringEfficiencyEta * kinematicTurnRate;
            State.TractorYawRateRadS = tractorYawRate;

            // Curvature kappa = yawRate / speed
            double kappa = Math.Abs(speedMs) > 0.05 ? (tractorYawRate / speedMs) : 0.0;

            // 3. Tractor rear sideslip beta_R from physics
            double betaR = ImplementSlipPhysics.CalculateSlipAngle(
                TractorSlipParams,
                tractorSlope.CrossSlopeRad,
                tractorSlope.GradeRad,
                speedMs,
                kappa);
            if (TractorNonlinearSlipResidualRad is { } tractorResidualFn)
            {
                betaR = Math.Clamp(
                    betaR + tractorResidualFn(tractorSlope.CrossSlopeRad, tractorSlope.GradeRad, speedMs, kappa),
                    -0.785398, 0.785398);
            }
            State.TractorRearSlipRad = betaR;

            // Tractor rear axle direction of travel: theta + beta_R
            double travelDir = State.TractorHeadingRad + State.TractorRearSlipRad;
            double vE = speedMs * Math.Sin(travelDir);
            double vN = speedMs * Math.Cos(travelDir);

            // Advance tractor position and heading
            State.TractorE += vE * subDt;
            State.TractorN += vN * subDt;
            State.TractorHeadingRad = NormalizeAngle(State.TractorHeadingRad + tractorYawRate * subDt);

            // 4. Hitch pin position and velocity
            double sinTh = Math.Sin(State.TractorHeadingRad);
            double cosTh = Math.Cos(State.TractorHeadingRad);

            double hitchE = State.TractorE - sinTh * _config.TractorHitchLength;
            double hitchN = State.TractorN - cosTh * _config.TractorHitchLength;

            // Pin velocity vector (vh, theta_h)
            double vHitchE = vE - _config.TractorHitchLength * tractorYawRate * cosTh;
            double vHitchN = vN + _config.TractorHitchLength * tractorYawRate * sinTh;
            double vHitch = Math.Sqrt(vHitchE * vHitchE + vHitchN * vHitchN);
            double thetaHitch = Math.Atan2(vHitchE, vHitchN);

            // 5. Update implement state based on linkage type
            switch (_config.LinkageType)
            {
                case ImplementLinkageType.FrontMounted:
                {
                    // Rigidly fixed to front hitch
                    State.ImplementHeadingRad = State.TractorHeadingRad;
                    State.WorkingPointHeadingRad = State.TractorHeadingRad;
                    State.WorkingPointE = State.TractorE + sinTh * _config.FrontHitchLength + cosTh * _config.ImplementOffset;
                    State.WorkingPointN = State.TractorN + cosTh * _config.FrontHitchLength - sinTh * _config.ImplementOffset;
                    State.ImplementAxleE = State.WorkingPointE;
                    State.ImplementAxleN = State.WorkingPointN;
                    State.ImplementYawRateRadS = tractorYawRate;
                    State.ImplementSlipRad = State.TractorRearSlipRad;
                    break;
                }
                case ImplementLinkageType.RearMounted:
                {
                    // Rigidly fixed to rear 3-point hitch
                    State.ImplementHeadingRad = State.TractorHeadingRad;
                    State.WorkingPointHeadingRad = State.TractorHeadingRad;
                    State.WorkingPointE = hitchE + cosTh * _config.ImplementOffset;
                    State.WorkingPointN = hitchN - sinTh * _config.ImplementOffset;
                    State.ImplementAxleE = State.WorkingPointE;
                    State.ImplementAxleN = State.WorkingPointN;
                    State.ImplementYawRateRadS = tractorYawRate;
                    State.ImplementSlipRad = State.TractorRearSlipRad;
                    break;
                }
                case ImplementLinkageType.Trailing:
                {
                    // Single trailing joint (Cariou et al. 2010):
                    // dot_psi = (vh / b) * sin(theta_h - psi - beta_I)
                    double implKappa = Math.Abs(speedMs) > 0.05 ? (State.ImplementYawRateRadS / speedMs) : 0.0;
                    double betaI = ImplementSlipPhysics.CalculateSlipAngle(
                        ImplementSlipParams,
                        implementSlope.CrossSlopeRad,
                        implementSlope.GradeRad,
                        vHitch,
                        implKappa);
                    if (ImplementNonlinearSlipResidualRad is { } implResidualFn)
                    {
                        betaI = Math.Clamp(
                            betaI + implResidualFn(implementSlope.CrossSlopeRad, implementSlope.GradeRad, vHitch, implKappa),
                            -0.785398, 0.785398);
                    }
                    State.ImplementSlipRad = betaI;

                    double b = Math.Max(0.1, _config.ImplementHitchLength);
                    double angleDiff = thetaHitch - State.ImplementHeadingRad - State.ImplementSlipRad;
                    double dotPsi = (vHitch / b) * Math.Sin(angleDiff);
                    State.ImplementYawRateRadS = dotPsi;

                    State.ImplementHeadingRad = NormalizeAngle(State.ImplementHeadingRad + dotPsi * subDt);
                    State.WorkingPointHeadingRad = State.ImplementHeadingRad;

                    // Implement axle position
                    double sinPsi = Math.Sin(State.ImplementHeadingRad);
                    double cosPsi = Math.Cos(State.ImplementHeadingRad);
                    State.ImplementAxleE = hitchE - sinPsi * b;
                    State.ImplementAxleN = hitchN - cosPsi * b;

                    // Working point
                    State.WorkingPointE = State.ImplementAxleE - sinPsi * _config.ToolToPivot + cosPsi * _config.ImplementOffset;
                    State.WorkingPointN = State.ImplementAxleN - cosPsi * _config.ToolToPivot - sinPsi * _config.ImplementOffset;
                    break;
                }
                case ImplementLinkageType.TowBetweenTractor:
                {
                    // Joint 1: Tank trailer
                    var tSlope = tankSlope ?? tractorSlope;
                    double tankKappa = Math.Abs(speedMs) > 0.05 ? (State.ImplementYawRateRadS / speedMs) : 0.0;
                    State.TankSlipRad = ImplementSlipPhysics.CalculateSlipAngle(
                        TankSlipParams,
                        tSlope.CrossSlopeRad,
                        tSlope.GradeRad,
                        vHitch,
                        tankKappa);

                    double bTank = Math.Max(0.1, _config.TankHitchLength);
                    double tankAngleDiff = thetaHitch - State.TankHeadingRad - State.TankSlipRad;
                    double dotPsiTank = (vHitch / bTank) * Math.Sin(tankAngleDiff);

                    State.TankHeadingRad = NormalizeAngle(State.TankHeadingRad + dotPsiTank * subDt);
                    double sinTank = Math.Sin(State.TankHeadingRad);
                    double cosTank = Math.Cos(State.TankHeadingRad);

                    State.TankAxleE = hitchE - sinTank * bTank;
                    State.TankAxleN = hitchN - cosTank * bTank;

                    // Joint 2: Rear hitch of tank to implement
                    double hitch2E = State.TankAxleE - sinTank * _config.TankRearHitch;
                    double hitch2N = State.TankAxleN - cosTank * _config.TankRearHitch;

                    double vTankAxleE = vHitchE - bTank * dotPsiTank * cosTank;
                    double vTankAxleN = vHitchN + bTank * dotPsiTank * sinTank;
                    double vHitch2E = vTankAxleE - _config.TankRearHitch * dotPsiTank * cosTank;
                    double vHitch2N = vTankAxleN + _config.TankRearHitch * dotPsiTank * sinTank;
                    double vHitch2 = Math.Sqrt(vHitch2E * vHitch2E + vHitch2N * vHitch2N);
                    double thetaHitch2 = Math.Atan2(vHitch2E, vHitch2N);

                    double implKappaTbt = Math.Abs(speedMs) > 0.05 ? (State.ImplementYawRateRadS / speedMs) : 0.0;
                    double betaITbt = ImplementSlipPhysics.CalculateSlipAngle(
                        ImplementSlipParams,
                        implementSlope.CrossSlopeRad,
                        implementSlope.GradeRad,
                        vHitch2,
                        implKappaTbt);
                    if (ImplementNonlinearSlipResidualRad is { } implResidualTbtFn)
                    {
                        betaITbt = Math.Clamp(
                            betaITbt + implResidualTbtFn(implementSlope.CrossSlopeRad, implementSlope.GradeRad, vHitch2, implKappaTbt),
                            -0.785398, 0.785398);
                    }
                    State.ImplementSlipRad = betaITbt;

                    double bImpl = Math.Max(0.1, _config.ImplementHitchLength);
                    double implAngleDiff = thetaHitch2 - State.ImplementHeadingRad - State.ImplementSlipRad;
                    double dotPsiImpl = (vHitch2 / bImpl) * Math.Sin(implAngleDiff);
                    State.ImplementYawRateRadS = dotPsiImpl;

                    State.ImplementHeadingRad = NormalizeAngle(State.ImplementHeadingRad + dotPsiImpl * subDt);
                    State.WorkingPointHeadingRad = State.ImplementHeadingRad;

                    double sinImpl = Math.Sin(State.ImplementHeadingRad);
                    double cosImpl = Math.Cos(State.ImplementHeadingRad);
                    State.ImplementAxleE = hitch2E - sinImpl * bImpl;
                    State.ImplementAxleN = hitch2N - cosImpl * bImpl;

                    State.WorkingPointE = State.ImplementAxleE - sinImpl * _config.ToolToPivot + cosImpl * _config.ImplementOffset;
                    State.WorkingPointN = State.ImplementAxleN - cosImpl * _config.ToolToPivot - sinImpl * _config.ImplementOffset;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Gets the tractor antenna position in ground plane including antenna roll lean.
    /// </summary>
    public (double E, double N) GetTractorAntennaPosition(double rollRad)
    {
        double sinH = Math.Sin(State.TractorHeadingRad);
        double cosH = Math.Cos(State.TractorHeadingRad);

        // Lateral antenna displacement due to roll: + roll = right down, antenna tilts right
        double rollDisplacement = _config.TractorAntennaHeight * Math.Sin(rollRad);
        double totalOffset = _config.TractorAntennaOffset + rollDisplacement;

        double e = State.TractorE + sinH * _config.TractorAntennaPivot + cosH * totalOffset;
        double n = State.TractorN + cosH * _config.TractorAntennaPivot - sinH * totalOffset;
        return (e, n);
    }

    /// <summary>
    /// Gets the implement antenna position in ground plane including antenna roll lean.
    /// </summary>
    public (double E, double N) GetImplementAntennaPosition(double rollRad)
    {
        double sinH = Math.Sin(State.ImplementHeadingRad);
        double cosH = Math.Cos(State.ImplementHeadingRad);

        double rollDisplacement = _config.ImplementAntennaHeight * Math.Sin(rollRad);
        double totalOffset = _config.ImplementAntennaOffset + rollDisplacement;

        double e = State.ImplementAxleE - sinH * _config.ImplementAntennaBehindAxle + cosH * totalOffset;
        double n = State.ImplementAxleN - cosH * _config.ImplementAntennaBehindAxle - sinH * totalOffset;
        return (e, n);
    }

    private static double NormalizeAngle(double rad)
    {
        const double twoPi = 2.0 * Math.PI;
        rad %= twoPi;
        if (rad < 0) rad += twoPi;
        return rad;
    }
}
