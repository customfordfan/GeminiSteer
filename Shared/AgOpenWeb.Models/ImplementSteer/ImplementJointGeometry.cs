// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Instantaneous geometric pose and hitch joint angles resolved from tractor and implement
/// receiver positions, roll attitude, and physical linkage dimensions.
/// </summary>
public readonly record struct JointGeometryResult(
    bool IsValid,
    ImplementLinkageType LinkageType,
    double TractorAxleE,
    double TractorAxleN,
    double TractorHeadingRad,
    double TractorHitchE,
    double TractorHitchN,
    double TankAxleE,
    double TankAxleN,
    double TankHeadingRad,
    double ImplementAxleE,
    double ImplementAxleN,
    double ImplementHeadingRad,
    double WorkingPointE,
    double WorkingPointN,
    double WorkingPointHeadingRad,
    double HitchJointAngleRad,
    double SecondHitchJointAngleRad,
    double CrabAngleRad,
    double TongueLengthResidualM,
    BorrowedRollResult RollResult)
{
    private const double RadToDeg = 180.0 / Math.PI;

    /// <summary>Tractor heading in degrees [0, 360).</summary>
    public double TractorHeadingDeg => TractorHeadingRad * RadToDeg;

    /// <summary>Tow-between tank heading in degrees [0, 360).</summary>
    public double TankHeadingDeg => TankHeadingRad * RadToDeg;

    /// <summary>Implement body heading in degrees [0, 360).</summary>
    public double ImplementHeadingDeg => ImplementHeadingRad * RadToDeg;

    /// <summary>Working point heading in degrees [0, 360).</summary>
    public double WorkingPointHeadingDeg => WorkingPointHeadingRad * RadToDeg;

    /// <summary>Primary hitch articulation angle in degrees (TractorHeading - FirstTowedHeading), wrapped to (-180, 180].</summary>
    public double HitchJointAngleDeg => HitchJointAngleRad * RadToDeg;

    /// <summary>Secondary hitch articulation angle in degrees (TankHeading - ImplementHeading) for TBT rigs, wrapped to (-180, 180].</summary>
    public double SecondHitchJointAngleDeg => SecondHitchJointAngleRad * RadToDeg;

    /// <summary>Net implement crab angle in degrees (ImplementHeading - TractorHeading), wrapped to (-180, 180].</summary>
    public double CrabAngleDeg => CrabAngleRad * RadToDeg;
}

/// <summary>
/// Pure zero-allocation kinematic geometry solver that calculates ground-level axle coordinates,
/// hitch joint angles, and working point poses directly from tractor and implement GNSS positions
/// and physical tongue/hitch measurements.
/// </summary>
public static class ImplementJointGeometry
{
    private const double TwoPi = 2.0 * Math.PI;

    /// <summary>
    /// Normalizes an angle in radians into [0, 2*pi).
    /// </summary>
    public static double NormalizeAngle(double rad)
    {
        if (!double.IsFinite(rad)) return 0.0;
        rad %= TwoPi;
        if (rad < 0.0) rad += TwoPi;
        return rad;
    }

    /// <summary>
    /// Wraps a signed angle difference in radians into (-pi, +pi].
    /// </summary>
    public static double WrapPi(double rad)
    {
        if (!double.IsFinite(rad)) return 0.0;
        rad %= TwoPi;
        if (rad <= -Math.PI) rad += TwoPi;
        else if (rad > Math.PI) rad -= TwoPi;
        return rad;
    }

    /// <summary>
    /// De-projects a tractor GNSS antenna position down to the ground-level tractor rear axle center,
    /// accounting for forward pivot offset, lateral antenna offset, and 3D roll lean.
    /// </summary>
    public static (double AxleE, double AxleN) DeprojectTractorAntennaToAxle(
        KinematicChainConfig config,
        double antennaE,
        double antennaN,
        double tractorHeadingRad,
        double tractorRollRad)
    {
        double sinH = Math.Sin(tractorHeadingRad);
        double cosH = Math.Cos(tractorHeadingRad);
        double totalOffset = config.TractorAntennaOffset + config.TractorAntennaHeight * Math.Sin(tractorRollRad);

        double axleE = antennaE - sinH * config.TractorAntennaPivot - cosH * totalOffset;
        double axleN = antennaN - cosH * config.TractorAntennaPivot + sinH * totalOffset;
        return (axleE, axleN);
    }

    /// <summary>
    /// Projects a ground-level tractor rear axle center up to the tractor GNSS antenna position
    /// given heading and roll angle.
    /// </summary>
    public static (double AntennaE, double AntennaN) ProjectTractorAxleToAntenna(
        KinematicChainConfig config,
        double tractorAxleE,
        double tractorAxleN,
        double tractorHeadingRad,
        double tractorRollRad)
    {
        double sinH = Math.Sin(tractorHeadingRad);
        double cosH = Math.Cos(tractorHeadingRad);
        double totalOffset = config.TractorAntennaOffset + config.TractorAntennaHeight * Math.Sin(tractorRollRad);

        double antE = tractorAxleE + sinH * config.TractorAntennaPivot + cosH * totalOffset;
        double antN = tractorAxleN + cosH * config.TractorAntennaPivot - sinH * totalOffset;
        return (antE, antN);
    }

    /// <summary>
    /// Projects an implement ground-level axle center up to the implement GNSS antenna position
    /// given implement heading and roll angle.
    /// </summary>
    public static (double AntennaE, double AntennaN) ProjectImplementAxleToAntenna(
        KinematicChainConfig config,
        double implementAxleE,
        double implementAxleN,
        double implementHeadingRad,
        double implementRollRad)
    {
        double sinPsi = Math.Sin(implementHeadingRad);
        double cosPsi = Math.Cos(implementHeadingRad);
        double totalOffset = config.ImplementAntennaOffset + config.ImplementAntennaHeight * Math.Sin(implementRollRad);

        double antE = implementAxleE - sinPsi * config.ImplementAntennaBehindAxle + cosPsi * totalOffset;
        double antN = implementAxleN - cosPsi * config.ImplementAntennaBehindAxle - sinPsi * totalOffset;
        return (antE, antN);
    }

    /// <summary>
    /// De-projects an implement GNSS antenna position to the ground-level implement axle center
    /// given a known implement heading and resolved implement roll angle.
    /// </summary>
    public static (double AxleE, double AxleN) DeprojectImplementAntennaToAxle(
        KinematicChainConfig config,
        double antennaE,
        double antennaN,
        double implementHeadingRad,
        double implementRollRad)
    {
        double sinPsi = Math.Sin(implementHeadingRad);
        double cosPsi = Math.Cos(implementHeadingRad);
        double totalOffset = config.ImplementAntennaOffset + config.ImplementAntennaHeight * Math.Sin(implementRollRad);

        double axleE = antennaE + sinPsi * config.ImplementAntennaBehindAxle - cosPsi * totalOffset;
        double axleN = antennaN + cosPsi * config.ImplementAntennaBehindAxle + sinPsi * totalOffset;
        return (axleE, axleN);
    }

    /// <summary>
    /// Computes the tractor hitch coupling point (front 3-point for FrontMounted; rear hitch/drawbar otherwise).
    /// </summary>
    public static (double HitchE, double HitchN) GetTractorHitchPosition(
        KinematicChainConfig config,
        double tractorAxleE,
        double tractorAxleN,
        double tractorHeadingRad)
    {
        double sinH = Math.Sin(tractorHeadingRad);
        double cosH = Math.Cos(tractorHeadingRad);

        if (config.LinkageType == ImplementLinkageType.FrontMounted)
        {
            return (
                tractorAxleE + sinH * config.FrontHitchLength,
                tractorAxleN + cosH * config.FrontHitchLength);
        }

        return (
            tractorAxleE - sinH * config.TractorHitchLength,
            tractorAxleN - cosH * config.TractorHitchLength);
    }

    /// <summary>
    /// Computes the implement working point position and heading from ground-level axle poses.
    /// </summary>
    public static (double WorkingE, double WorkingN, double WorkingHeadingRad) ComputeWorkingPoint(
        KinematicChainConfig config,
        double tractorAxleE,
        double tractorAxleN,
        double tractorHeadingRad,
        double implementAxleE,
        double implementAxleN,
        double implementHeadingRad)
    {
        switch (config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
            {
                double sinTh = Math.Sin(tractorHeadingRad);
                double cosTh = Math.Cos(tractorHeadingRad);
                return (
                    tractorAxleE + sinTh * config.FrontHitchLength + cosTh * config.ImplementOffset,
                    tractorAxleN + cosTh * config.FrontHitchLength - sinTh * config.ImplementOffset,
                    NormalizeAngle(tractorHeadingRad));
            }

            case ImplementLinkageType.RearMounted:
            {
                double sinTh = Math.Sin(tractorHeadingRad);
                double cosTh = Math.Cos(tractorHeadingRad);
                double hitchE = tractorAxleE - sinTh * config.TractorHitchLength;
                double hitchN = tractorAxleN - cosTh * config.TractorHitchLength;
                return (
                    hitchE + cosTh * config.ImplementOffset,
                    hitchN - sinTh * config.ImplementOffset,
                    NormalizeAngle(tractorHeadingRad));
            }

            case ImplementLinkageType.Trailing:
            case ImplementLinkageType.TowBetweenTractor:
            default:
            {
                double sinPsi = Math.Sin(implementHeadingRad);
                double cosPsi = Math.Cos(implementHeadingRad);
                return (
                    implementAxleE - sinPsi * config.ToolToPivot + cosPsi * config.ImplementOffset,
                    implementAxleN - cosPsi * config.ToolToPivot - sinPsi * config.ImplementOffset,
                    NormalizeAngle(implementHeadingRad));
            }
        }
    }

    /// <summary>
    /// Solves the exact closed-form implement body heading from a hitch pin coordinate (E_h, N_h)
    /// and a trailing implement antenna coordinate (E_ant, N_ant), accounting for tongue length,
    /// longitudinal antenna-behind-axle offset, lateral antenna offset, and 3D roll tilt.
    /// </summary>
    public static bool TrySolveTrailingHeadingFromAntenna(
        KinematicChainConfig config,
        double hitchE,
        double hitchN,
        double implementAntennaE,
        double implementAntennaN,
        double implementRollRad,
        out double implementHeadingRad,
        out double tongueLengthResidualM)
    {
        implementHeadingRad = 0.0;
        tongueLengthResidualM = 0.0;

        double longitudinalArm = config.ImplementHitchLength + config.ImplementAntennaBehindAxle;
        if (longitudinalArm < 0.05 ||
            !double.IsFinite(hitchE) || !double.IsFinite(hitchN) ||
            !double.IsFinite(implementAntennaE) || !double.IsFinite(implementAntennaN))
        {
            return false;
        }

        double totalLateralOffset = config.ImplementAntennaOffset + config.ImplementAntennaHeight * Math.Sin(implementRollRad);
        double dE = hitchE - implementAntennaE;
        double dN = hitchN - implementAntennaN;
        double measuredDist = Math.Sqrt(dE * dE + dN * dN);
        if (measuredDist < 0.05)
        {
            return false;
        }

        double expectedDist = Math.Sqrt(longitudinalArm * longitudinalArm + totalLateralOffset * totalLateralOffset);
        tongueLengthResidualM = measuredDist - expectedDist;

        // Exact polar solution of:
        //   dE = longitudinalArm * sin(psi) - totalLateralOffset * cos(psi)
        //   dN = longitudinalArm * cos(psi) + totalLateralOffset * sin(psi)
        double alphaOffset = Math.Atan2(totalLateralOffset, longitudinalArm);
        double bearingToHitch = Math.Atan2(dE, dN);
        implementHeadingRad = NormalizeAngle(bearingToHitch + alphaOffset);
        return true;
    }

    /// <summary>
    /// Resolves full kinematic chain geometry and joint angles from tractor and optional implement
    /// receiver fixes, supporting dedicated implement roll sensors or borrowed tractor-track roll.
    /// </summary>
    public static JointGeometryResult SolveFromReceivers(
        KinematicChainConfig config,
        SimulatedReceiverFix tractorFix,
        SimulatedReceiverFix? implementFix,
        IBorrowedRollService? borrowedRollService = null,
        ITractorTrackMemory? trackMemory = null,
        bool hasDedicatedImplementRoll = false,
        double? priorTankHeadingRad = null,
        bool implementHasDualHeading = false)
    {
        ArgumentNullException.ThrowIfNull(config);

        double tractorHeading = NormalizeAngle(tractorFix.HeadingRad);
        var (tractorAxleE, tractorAxleN) = DeprojectTractorAntennaToAxle(
            config,
            tractorFix.Easting,
            tractorFix.Northing,
            tractorHeading,
            tractorFix.RollRad);

        var (hitchE, hitchN) = GetTractorHitchPosition(config, tractorAxleE, tractorAxleN, tractorHeading);

        // Mounted implements (no joint): receiver is optional; if fitted, use it to refine working point
        if (config.LinkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted)
        {
            var defaultRollResult = new BorrowedRollResult(
                ImplementRollSource.Sensor,
                BorrowedRollStatus.UsingDedicatedSensor,
                tractorFix.RollRad,
                tractorFix.PitchRad,
                IsValid: true,
                ShouldDisengageAutoSteer: false,
                OperatorWarningRequired: false,
                SpatialDistanceM: 0.0,
                TrailDistanceFromTractorM: 0.0,
                Reason: "Mounted implement shares tractor attitude");

            var (wpE, wpN, wpHeading) = ComputeWorkingPoint(
                config, tractorAxleE, tractorAxleN, tractorHeading, 0.0, 0.0, tractorHeading);

            double implAxleE = wpE;
            double implAxleN = wpN;
            double residualM = 0.0;

            if (implementFix.HasValue)
            {
                var iFix = implementFix.Value;
                var resolvedRoll = ResolveRollForImplement(
                    borrowedRollService,
                    trackMemory,
                    wpE,
                    wpN,
                    tractorHeading,
                    hasDedicatedImplementRoll || iFix.RollSource == ImplementRollSource.Sensor,
                    iFix.RollRad,
                    iFix.PitchRad,
                    sensorValid: iFix.IsRtkFixed);

                defaultRollResult = resolvedRoll;
                var (deprojE, deprojN) = DeprojectImplementAntennaToAxle(
                    config, iFix.Easting, iFix.Northing, tractorHeading, resolvedRoll.RollRad);

                double dx = deprojE - wpE;
                double dy = deprojN - wpN;
                residualM = Math.Sqrt(dx * dx + dy * dy);
                implAxleE = deprojE;
                implAxleN = deprojN;
                wpE = deprojE;
                wpN = deprojN;
            }

            return new JointGeometryResult(
                IsValid: tractorFix.IsRtkFixed && !defaultRollResult.ShouldDisengageAutoSteer,
                config.LinkageType,
                tractorAxleE,
                tractorAxleN,
                tractorHeading,
                hitchE,
                hitchN,
                TankAxleE: 0.0,
                TankAxleN: 0.0,
                TankHeadingRad: 0.0,
                implAxleE,
                implAxleN,
                ImplementHeadingRad: tractorHeading,
                wpE,
                wpN,
                wpHeading,
                HitchJointAngleRad: 0.0,
                SecondHitchJointAngleRad: 0.0,
                CrabAngleRad: 0.0,
                TongueLengthResidualM: residualM,
                defaultRollResult);
        }

        // Jointed implements require an implement receiver fix for direct geometric joint calculation
        if (!implementFix.HasValue)
        {
            var missingRoll = new BorrowedRollResult(
                ImplementRollSource.None,
                BorrowedRollStatus.SafetyBoundExceeded,
                0.0,
                0.0,
                IsValid: false,
                ShouldDisengageAutoSteer: true,
                OperatorWarningRequired: true,
                0.0,
                0.0,
                "Implement receiver fix missing");

            return new JointGeometryResult(
                IsValid: false,
                config.LinkageType,
                tractorAxleE,
                tractorAxleN,
                tractorHeading,
                hitchE,
                hitchN,
                0.0, 0.0, 0.0,
                0.0, 0.0, tractorHeading,
                0.0, 0.0, tractorHeading,
                0.0, 0.0, 0.0, 0.0,
                missingRoll);
        }

        var implFixVal = implementFix.Value;
        bool useDedicatedRoll = hasDedicatedImplementRoll || implFixVal.RollSource == ImplementRollSource.Sensor;
        bool useDualHeading = implementHasDualHeading || implFixVal.HasDualHeading;

        if (config.LinkageType == ImplementLinkageType.Trailing)
        {
            double rollGuess = useDedicatedRoll ? implFixVal.RollRad : 0.0;
            if (!TrySolveTrailingHeadingFromAntenna(
                    config, hitchE, hitchN, implFixVal.Easting, implFixVal.Northing, rollGuess,
                    out double psi, out double residualM))
            {
                return InvalidResult(config.LinkageType, tractorAxleE, tractorAxleN, tractorHeading, hitchE, hitchN);
            }

            BorrowedRollResult rollRes = default;
            double b = Math.Max(0.1, config.ImplementHitchLength);

            // Two refinement passes resolve borrowed roll at the exact ground axle coordinate and re-solve psi
            int iterations = useDedicatedRoll ? 1 : 2;
            for (int iter = 0; iter < iterations; iter++)
            {
                double axleGuessE = hitchE - Math.Sin(psi) * b;
                double axleGuessN = hitchN - Math.Cos(psi) * b;

                rollRes = ResolveRollForImplement(
                    borrowedRollService,
                    trackMemory,
                    axleGuessE,
                    axleGuessN,
                    psi,
                    useDedicatedRoll,
                    implFixVal.RollRad,
                    implFixVal.PitchRad,
                    sensorValid: implFixVal.IsRtkFixed);

                if (!TrySolveTrailingHeadingFromAntenna(
                        config, hitchE, hitchN, implFixVal.Easting, implFixVal.Northing, rollRes.RollRad,
                        out psi, out residualM))
                {
                    return InvalidResult(config.LinkageType, tractorAxleE, tractorAxleN, tractorHeading, hitchE, hitchN);
                }
            }

            if (useDualHeading)
            {
                psi = NormalizeAngle(implFixVal.HeadingRad);
            }

            double sinPsi = Math.Sin(psi);
            double cosPsi = Math.Cos(psi);
            double implAxleE = hitchE - sinPsi * b;
            double implAxleN = hitchN - cosPsi * b;

            var (wpE, wpN, wpH) = ComputeWorkingPoint(
                config, tractorAxleE, tractorAxleN, tractorHeading, implAxleE, implAxleN, psi);

            double joint1 = WrapPi(tractorHeading - psi);
            double crab = WrapPi(psi - tractorHeading);

            return new JointGeometryResult(
                IsValid: tractorFix.IsRtkFixed && implFixVal.IsRtkFixed && !rollRes.ShouldDisengageAutoSteer,
                config.LinkageType,
                tractorAxleE,
                tractorAxleN,
                tractorHeading,
                hitchE,
                hitchN,
                TankAxleE: 0.0,
                TankAxleN: 0.0,
                TankHeadingRad: 0.0,
                implAxleE,
                implAxleN,
                psi,
                wpE,
                wpN,
                wpH,
                HitchJointAngleRad: joint1,
                SecondHitchJointAngleRad: 0.0,
                CrabAngleRad: crab,
                TongueLengthResidualM: residualM,
                rollRes);
        }

        // TowBetweenTractor (2 articulated joints: tractor hitch -> tank -> implement)
        {
            double bTank = Math.Max(0.1, config.TankHitchLength);
            double tankTotalLen = bTank + config.TankRearHitch;
            double bImpl = Math.Max(0.1, config.ImplementHitchLength);

            // Overall bearing from implement antenna to tractor hitch for cold-start fallback
            double totalDE = hitchE - implFixVal.Easting;
            double totalDN = hitchN - implFixVal.Northing;
            if (totalDE * totalDE + totalDN * totalDN < 0.05)
            {
                return InvalidResult(config.LinkageType, tractorAxleE, tractorAxleN, tractorHeading, hitchE, hitchN);
            }

            double overallAzimuth = NormalizeAngle(Math.Atan2(totalDE, totalDN));
            double psiTank = NormalizeAngle(priorTankHeadingRad ?? overallAzimuth);

            // If implement has a dual-antenna heading sensor, tank rear hitch is directly determined from implement pose
            double rollGuess = useDedicatedRoll ? implFixVal.RollRad : 0.0;
            double psiImpl = overallAzimuth;
            double residualM = 0.0;
            BorrowedRollResult rollRes = default;

            int iterations = useDedicatedRoll ? 1 : 2;
            for (int iter = 0; iter < iterations; iter++)
            {
                if (useDualHeading)
                {
                    psiImpl = NormalizeAngle(implFixVal.HeadingRad);
                    var (deprojAxleE, deprojAxleN) = DeprojectImplementAntennaToAxle(
                        config, implFixVal.Easting, implFixVal.Northing, psiImpl, rollGuess);
                    double hitch2FromImplE = deprojAxleE + Math.Sin(psiImpl) * bImpl;
                    double hitch2FromImplN = deprojAxleN + Math.Cos(psiImpl) * bImpl;
                    psiTank = NormalizeAngle(Math.Atan2(hitchE - hitch2FromImplE, hitchN - hitch2FromImplN));
                }

                double sinTank = Math.Sin(psiTank);
                double cosTank = Math.Cos(psiTank);
                double hitch2E = hitchE - sinTank * tankTotalLen;
                double hitch2N = hitchN - cosTank * tankTotalLen;

                if (!TrySolveTrailingHeadingFromAntenna(
                        config, hitch2E, hitch2N, implFixVal.Easting, implFixVal.Northing, rollGuess,
                        out double solvedPsiImpl, out residualM))
                {
                    return InvalidResult(config.LinkageType, tractorAxleE, tractorAxleN, tractorHeading, hitchE, hitchN);
                }

                if (!useDualHeading)
                {
                    psiImpl = solvedPsiImpl;
                }

                double implAxleGuessE = hitch2E - Math.Sin(psiImpl) * bImpl;
                double implAxleGuessN = hitch2N - Math.Cos(psiImpl) * bImpl;

                rollRes = ResolveRollForImplement(
                    borrowedRollService,
                    trackMemory,
                    implAxleGuessE,
                    implAxleGuessN,
                    psiImpl,
                    useDedicatedRoll,
                    implFixVal.RollRad,
                    implFixVal.PitchRad,
                    sensorValid: implFixVal.IsRtkFixed);

                rollGuess = rollRes.RollRad;
            }

            double sinT = Math.Sin(psiTank);
            double cosT = Math.Cos(psiTank);
            double tankAxleE = hitchE - sinT * bTank;
            double tankAxleN = hitchN - cosT * bTank;
            double finalHitch2E = tankAxleE - sinT * config.TankRearHitch;
            double finalHitch2N = tankAxleN - cosT * config.TankRearHitch;

            double sinI = Math.Sin(psiImpl);
            double cosI = Math.Cos(psiImpl);
            double implAxleE = finalHitch2E - sinI * bImpl;
            double implAxleN = finalHitch2N - cosI * bImpl;

            var (wpE, wpN, wpH) = ComputeWorkingPoint(
                config, tractorAxleE, tractorAxleN, tractorHeading, implAxleE, implAxleN, psiImpl);

            return new JointGeometryResult(
                IsValid: tractorFix.IsRtkFixed && implFixVal.IsRtkFixed && !rollRes.ShouldDisengageAutoSteer,
                config.LinkageType,
                tractorAxleE,
                tractorAxleN,
                tractorHeading,
                hitchE,
                hitchN,
                tankAxleE,
                tankAxleN,
                psiTank,
                implAxleE,
                implAxleN,
                psiImpl,
                wpE,
                wpN,
                wpH,
                HitchJointAngleRad: WrapPi(tractorHeading - psiTank),
                SecondHitchJointAngleRad: WrapPi(psiTank - psiImpl),
                CrabAngleRad: WrapPi(psiImpl - tractorHeading),
                TongueLengthResidualM: residualM,
                rollRes);
        }
    }

    private static BorrowedRollResult ResolveRollForImplement(
        IBorrowedRollService? borrowedRollService,
        ITractorTrackMemory? trackMemory,
        double axleE,
        double axleN,
        double headingRad,
        bool hasDedicatedSensor,
        double sensorRollRad,
        double sensorPitchRad,
        bool sensorValid)
    {
        if (borrowedRollService is not null)
        {
            return borrowedRollService.ResolveImplementRoll(
                trackMemory,
                axleE,
                axleN,
                headingRad,
                hasDedicatedSensor,
                sensorRollRad,
                sensorPitchRad,
                sensorValid);
        }

        if (hasDedicatedSensor)
        {
            return new BorrowedRollResult(
                 sensorValid ? ImplementRollSource.Sensor : ImplementRollSource.None,
                sensorValid ? BorrowedRollStatus.UsingDedicatedSensor : BorrowedRollStatus.DedicatedSensorLost,
                sensorValid ? sensorRollRad : 0.0,
                sensorValid ? sensorPitchRad : 0.0,
                IsValid: sensorValid,
                ShouldDisengageAutoSteer: !sensorValid,
                OperatorWarningRequired: !sensorValid,
                0.0,
                0.0,
                sensorValid ? "Dedicated implement roll sensor healthy" : "Implement roll sensor lost");
        }

        return new BorrowedRollResult(
            ImplementRollSource.None,
            BorrowedRollStatus.TrackMemoryEmpty,
            0.0,
            0.0,
            IsValid: false,
            ShouldDisengageAutoSteer: false,
            OperatorWarningRequired: true,
            0.0,
            0.0,
            "No roll sensor or borrowed-roll service configured");
    }

    private static JointGeometryResult InvalidResult(
        ImplementLinkageType linkageType,
        double tractorAxleE,
        double tractorAxleN,
        double tractorHeading,
        double hitchE,
        double hitchN)
    {
        var invalidRoll = new BorrowedRollResult(
            ImplementRollSource.None,
            BorrowedRollStatus.SafetyBoundExceeded,
            0.0,
            0.0,
            IsValid: false,
            ShouldDisengageAutoSteer: true,
            OperatorWarningRequired: true,
            0.0,
            0.0,
            "Invalid or degenerate receiver geometry");

        return new JointGeometryResult(
            IsValid: false,
            linkageType,
            tractorAxleE,
            tractorAxleN,
            tractorHeading,
            hitchE,
            hitchN,
            0.0, 0.0, 0.0,
            0.0, 0.0, tractorHeading,
            0.0, 0.0, tractorHeading,
            0.0, 0.0, 0.0, 0.0,
            invalidRoll);
    }
}
