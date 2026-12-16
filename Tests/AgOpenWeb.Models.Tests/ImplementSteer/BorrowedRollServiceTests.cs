// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class BorrowedRollServiceTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void DedicatedSensorHealthy_UsesSensorWithoutOperatorWarning()
    {
        var svc = new BorrowedRollService();
        var res = svc.ResolveImplementRoll(
            trackMemory: null,
            implementAxleEasting: 0.0,
            implementAxleNorthing: 0.0,
            implementHeadingRad: 0.0,
            hasDedicatedSensor: true,
            sensorRollRad: 7.5 * DegToRad,
            sensorPitchRad: -2.0 * DegToRad,
            sensorRollValid: true);

        Assert.That(res.Source, Is.EqualTo(ImplementRollSource.Sensor));
        Assert.That(res.Status, Is.EqualTo(BorrowedRollStatus.UsingDedicatedSensor));
        Assert.That(res.IsValid, Is.True);
        Assert.That(res.ShouldDisengageAutoSteer, Is.False);
        Assert.That(res.OperatorWarningRequired, Is.False);
        Assert.That(res.RollDeg, Is.EqualTo(7.5).Within(1e-6));
        Assert.That(res.PitchDeg, Is.EqualTo(-2.0).Within(1e-6));
    }

    [Test]
    public void DedicatedSensorLost_NeverMasksHardwareFailure_DisengagesAutoSteer()
    {
        // Hard Rule: Never cover up hardware failure by silently borrowing tractor roll
        var memory = new TractorTrackSpatialMemory();
        memory.RecordPose(0.0, 0.0, 0.0, 8.0 * DegToRad, 0.0, 100.0, 1000);

        var svc = new BorrowedRollService();
        var res = svc.ResolveImplementRoll(
            memory,
            implementAxleEasting: 0.0,
            implementAxleNorthing: 0.0,
            implementHeadingRad: 0.0,
            hasDedicatedSensor: true,
            sensorRollRad: 0.0,
            sensorPitchRad: 0.0,
            sensorRollValid: false);

        Assert.That(res.Status, Is.EqualTo(BorrowedRollStatus.DedicatedSensorLost));
        Assert.That(res.Source, Is.EqualTo(ImplementRollSource.None));
        Assert.That(res.IsValid, Is.False);
        Assert.That(res.ShouldDisengageAutoSteer, Is.True);
    }

    [Test]
    public void BorrowedRoll_MatchesSimulatorAntennaLeanErrorCharacteristics()
    {
        // Gate verification: error = AntennaHeight * sin(|trueRoll - borrowedRoll|)
        // At AntennaHeight = 2.0 m:
        //   2 deg diff -> 0.0698 m (~7 cm)
        //   5 deg diff -> 0.1743 m (~17 cm)
        //   8 deg diff (fallback 0 roll) -> 0.2783 m (~28 cm)
        const double antennaHeightM = 2.00;
        var config = new KinematicChainConfig
        {
            TractorHitchLength = 1.0,
            ImplementHitchLength = 4.0,
            ImplementAntennaHeight = antennaHeightM
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0); // Implement axle at (0, -5)
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };

        var memory = new TractorTrackSpatialMemory();
        var borrowedSvc = new BorrowedRollService();
        var terrain8Deg = new UniformSlopeSurface(8.0, 90.0);
        double trueRollRad = 8.0 * DegToRad;

        // Case A: 2 deg roll difference (6 deg borrowed vs 8 deg true)
        sim.TrackBuffer.AddFix(0.0, -5.0, 6.0 * DegToRad, 0.0, 100.0, 1000);
        memory.RecordPose(0.0, -5.0, 0.0, 6.0 * DegToRad, 0.0, 100.0, 1000);

        var (_, simFix2) = sim.GenerateFixes(chain, terrain8Deg);
        var resolved2 = borrowedSvc.ResolveImplementRoll(memory, 0.0, -5.0, 0.0, hasDedicatedSensor: false);
        double calcErr2 = BorrowedRollService.CalculateAntennaLeanErrorM(antennaHeightM, trueRollRad, resolved2.RollRad);

        Assert.That(resolved2.Status, Is.EqualTo(BorrowedRollStatus.BorrowedOk));
        Assert.That(resolved2.OperatorWarningRequired, Is.True);
        Assert.That(calcErr2, Is.EqualTo(simFix2!.Value.AntennaLeanErrorM).Within(1e-6));
        Assert.That(calcErr2, Is.EqualTo(0.0698).Within(0.0005));

        // Case B: 5 deg roll difference (3 deg borrowed vs 8 deg true)
        sim.Reset();
        sim.ImplementRollMode = ImplementRollSource.BorrowedFromTractor;
        sim.TrackBuffer.AddFix(0.0, -5.0, 3.0 * DegToRad, 0.0, 100.0, 1000);

        memory.Reset();
        memory.RecordPose(0.0, -5.0, 0.0, 3.0 * DegToRad, 0.0, 100.0, 1000);

        var (_, simFix5) = sim.GenerateFixes(chain, terrain8Deg);
        var resolved5 = borrowedSvc.ResolveImplementRoll(memory, 0.0, -5.0, 0.0, hasDedicatedSensor: false);
        double calcErr5 = BorrowedRollService.CalculateAntennaLeanErrorM(antennaHeightM, trueRollRad, resolved5.RollRad);

        Assert.That(calcErr5, Is.EqualTo(simFix5!.Value.AntennaLeanErrorM).Within(1e-6));
        Assert.That(calcErr5, Is.EqualTo(0.1743).Within(0.0005));
    }

    [Test]
    public void SafetyFallbacks_EmptyMemory_OutOfBuffer_OffTrack_AndImplausibleRoll()
    {
        var svc = new BorrowedRollService(new BorrowedRollOptions
        {
            MaxBufferDistanceM = 50.0,
            MaxSpatialDeviationM = 2.5,
            MaxPlausibleRollDeg = 35.0
        });
        var memory = new TractorTrackSpatialMemory();

        // 1. Empty memory
        var emptyRes = svc.ResolveImplementRoll(memory, 0.0, 0.0, 0.0);
        Assert.That(emptyRes.Status, Is.EqualTo(BorrowedRollStatus.TrackMemoryEmpty));
        Assert.That(emptyRes.IsValid, Is.False);
        Assert.That(emptyRes.RollRad, Is.EqualTo(0.0));

        // Drive tractor 70 m North from N = 0 to N = 70
        for (int i = 0; i <= 140; i++)
        {
            memory.RecordPose(0.0, i * 0.5, 0.0, 6.0 * DegToRad, 0.0, 100.0, 1000 + i * 50);
        }

        // 2. Within 50 m buffer (at N = 30 -> trail distance = 40 m <= 50 m)
        var validRes = svc.ResolveImplementRoll(memory, 0.2, 30.0, 0.0);
        Assert.That(validRes.Status, Is.EqualTo(BorrowedRollStatus.BorrowedOk));
        Assert.That(validRes.IsValid, Is.True);
        Assert.That(validRes.TrailDistanceFromTractorM, Is.EqualTo(40.0).Within(0.1));

        // 3. Exceeding 50 m buffer (at N = 10 -> trail distance = 60 m > 50 m)
        var staleRes = svc.ResolveImplementRoll(memory, 0.2, 10.0, 0.0);
        Assert.That(staleRes.Status, Is.EqualTo(BorrowedRollStatus.OutOfBufferDistance));
        Assert.That(staleRes.IsValid, Is.False);
        Assert.That(staleRes.RollRad, Is.EqualTo(0.0));
        Assert.That(staleRes.TrailDistanceFromTractorM, Is.GreaterThan(50.0));

        // 4. Laterally off tractor track (at E = 6.0, N = 50.0 -> 6.0 m > 2.5 m)
        var offTrackRes = svc.ResolveImplementRoll(memory, 6.0, 50.0, 0.0);
        Assert.That(offTrackRes.Status, Is.EqualTo(BorrowedRollStatus.OffTractorTrack));
        Assert.That(offTrackRes.IsValid, Is.False);
        Assert.That(offTrackRes.RollRad, Is.EqualTo(0.0));

        // 5. Implausible roll angle (> 35 deg)
        memory.RecordPose(0.0, 72.0, 0.0, 42.0 * DegToRad, 0.0, 100.0, 20000);
        var unsafeRes = svc.ResolveImplementRoll(memory, 0.0, 72.0, 0.0);
        Assert.That(unsafeRes.Status, Is.EqualTo(BorrowedRollStatus.SafetyBoundExceeded));
        Assert.That(unsafeRes.IsValid, Is.False);
        Assert.That(unsafeRes.ShouldDisengageAutoSteer, Is.True);
    }

    [Test]
    public void DeprojectAntennaToAxle_RemovesRollInducedLateralOffsetOnSideHill()
    {
        var config = new KinematicChainConfig
        {
            ImplementAntennaHeight = 2.20,
            ImplementAntennaBehindAxle = 0.40,
            ImplementAntennaOffset = 0.15
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(10.0, 25.0, headingRad: 0.35);

        double trueRollRad = 8.5 * DegToRad;
        var (antE, antN) = chain.GetImplementAntennaPosition(trueRollRad);

        // Seed tractor track along implement heading through implement's true axle
        var memory = new TractorTrackSpatialMemory();
        double sinH = Math.Sin(chain.State.ImplementHeadingRad);
        double cosH = Math.Cos(chain.State.ImplementHeadingRad);
        for (int s = -4; s <= 12; s++)
        {
            double d = s * 0.5;
            memory.RecordPose(
                chain.State.ImplementAxleE + sinH * d,
                chain.State.ImplementAxleN + cosH * d,
                chain.State.ImplementHeadingRad,
                trueRollRad,
                0.0,
                100.0,
                1000 + s * 50);
        }

        var svc = new BorrowedRollService();
        var (estAxleE, estAxleN, rollRes) = svc.DeprojectAntennaToAxle(
            memory,
            antE,
            antN,
            chain.State.ImplementHeadingRad,
            config.ImplementAntennaHeight,
            config.ImplementAntennaBehindAxle,
            config.ImplementAntennaOffset,
            hasDedicatedSensor: false);

        Assert.That(rollRes.Status, Is.EqualTo(BorrowedRollStatus.BorrowedOk));
        Assert.That(estAxleE, Is.EqualTo(chain.State.ImplementAxleE).Within(1e-4));
        Assert.That(estAxleN, Is.EqualTo(chain.State.ImplementAxleN).Within(1e-4));
    }
}
