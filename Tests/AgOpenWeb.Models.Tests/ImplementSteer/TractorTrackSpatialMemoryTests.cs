// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class TractorTrackSpatialMemoryTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void EmptyMemory_TryQueryAt_ReturnsFalse()
    {
        var memory = new TractorTrackSpatialMemory();

        bool found = memory.TryQueryAt(0.0, 0.0, 0.0, maxSearchRadiusM: 2.5, out _);

        Assert.That(found, Is.False);
        Assert.That(memory.Count, Is.EqualTo(0));
    }

    [Test]
    public void RecordPose_DecimatesSubIntervalSamples_AndTracksLiveDistance()
    {
        var memory = new TractorTrackSpatialMemory(new TractorTrackMemoryOptions { SampleIntervalM = 0.25 });

        memory.RecordPose(0.0, 0.0, 0.0, 0.05, 0.0, 100.0, timestampMs: 1000);
        Assert.That(memory.Count, Is.EqualTo(1));

        // Sub-interval move of 0.12 m: not stored as a new node, but live distance updates
        memory.RecordPose(0.0, 0.12, 0.0, 0.05, 0.0, 100.0, timestampMs: 1050);
        Assert.That(memory.Count, Is.EqualTo(1));
        Assert.That(memory.TotalDistanceM, Is.EqualTo(0.12).Within(1e-6));

        // Move to 0.30 m: stored as sample #2
        memory.RecordPose(0.0, 0.30, 0.0, 0.06, 0.0, 100.0, timestampMs: 1120);
        Assert.That(memory.Count, Is.EqualTo(2));
        Assert.That(memory.TotalDistanceM, Is.EqualTo(0.30).Within(1e-6));
    }

    [Test]
    public void SegmentProjection_InterpolatesAttitudeContinuouslyBetweenSamples()
    {
        var memory = new TractorTrackSpatialMemory(new TractorTrackMemoryOptions { SampleIntervalM = 1.0 });

        // Sample 1 at N = 0 with 2 deg roll; Sample 2 at N = 2.0 with 6 deg roll
        memory.RecordPose(0.0, 0.0, 0.0, 2.0 * DegToRad, 0.0, 100.0, 1000);
        memory.RecordPose(0.0, 2.0, 0.0, 6.0 * DegToRad, 0.0, 102.0, 2000);

        // Query at midpoint N = 1.0, slightly offset E = 0.20 m
        bool found = memory.TryQueryAt(0.20, 1.0, queryHeadingRad: 0.0, maxSearchRadiusM: 1.0, out var res);

        Assert.That(found, Is.True);
        Assert.That(res.ProjectedEasting, Is.EqualTo(0.0).Within(1e-6));
        Assert.That(res.ProjectedNorthing, Is.EqualTo(1.0).Within(1e-6));
        Assert.That(res.SpatialDistanceM, Is.EqualTo(0.20).Within(1e-6));
        Assert.That(res.TrailDistanceFromTractorM, Is.EqualTo(1.0).Within(1e-6));
        Assert.That(res.InterpolatedSlope.ElevationM, Is.EqualTo(101.0).Within(1e-6));
        Assert.That(res.InterpolatedSlope.RollDeg, Is.EqualTo(4.0).Within(0.05));
    }

    [Test]
    public void HeadingTransformation_OpposingAndPerpendicularHeadings_TransformsAttitudeCorrectly()
    {
        var memory = new TractorTrackSpatialMemory();

        // Tractor drove North (heading = 0) on an 8 deg East-falling side hill (Roll = +8 deg, Pitch = 0)
        memory.RecordPose(10.0, 10.0, headingRad: 0.0, rollRad: 8.0 * DegToRad, pitchRad: 0.0, elevationM: 95.0, timestampMs: 1000);
        memory.RecordPose(10.0, 12.0, headingRad: 0.0, rollRad: 8.0 * DegToRad, pitchRad: 0.0, elevationM: 95.0, timestampMs: 1500);

        // 1. Same heading (North): Roll = +8 deg, Pitch = 0
        Assert.That(memory.TryQueryAt(10.0, 11.0, 0.0, 1.0, out var sameDir), Is.True);
        Assert.That(sameDir.InterpolatedSlope.RollDeg, Is.EqualTo(8.0).Within(1e-6));
        Assert.That(sameDir.InterpolatedSlope.PitchDeg, Is.EqualTo(0.0).Within(1e-6));

        // 2. Opposite heading (South = 180 deg): left side is now downhill -> Roll = -8 deg!
        Assert.That(memory.TryQueryAt(10.0, 11.0, Math.PI, 1.0, out var oppDir), Is.True);
        Assert.That(oppDir.InterpolatedSlope.RollDeg, Is.EqualTo(-8.0).Within(1e-6));
        Assert.That(oppDir.InterpolatedSlope.PitchDeg, Is.EqualTo(0.0).Within(1e-6));

        // 3. Perpendicular heading (East = 90 deg): driving straight downhill -> Roll = 0, Pitch = -8 deg!
        Assert.That(memory.TryQueryAt(10.0, 11.0, Math.PI * 0.5, 1.0, out var eastDir), Is.True);
        Assert.That(eastDir.InterpolatedSlope.RollDeg, Is.EqualTo(0.0).Within(1e-6));
        Assert.That(eastDir.InterpolatedSlope.PitchDeg, Is.EqualTo(-8.0).Within(1e-6));
    }

    [Test]
    public void MultiPassStorage_IndexesMultiplePassesAndSupportsCurrentPassFiltering()
    {
        var memory = new TractorTrackSpatialMemory();

        // Record 6 parallel 100 m passes spaced 8 m apart
        for (int pass = 0; pass < 6; pass++)
        {
            if (pass > 0) memory.StartNewPass();
            double easting = pass * 8.0;
            double rollRad = (pass + 1) * DegToRad;

            for (double n = 0.0; n <= 100.0; n += 0.5)
            {
                memory.RecordPose(easting, n, 0.0, rollRad, 0.0, 100.0, timestampMs: pass * 100_000L + (long)(n * 100));
            }
        }

        Assert.That(memory.CurrentPassIndex, Is.EqualTo(5));

        // Cross-pass query at Pass 1 (E = 8.0, N = 50.0 -> roll = 2 deg)
        Assert.That(memory.TryQueryAt(8.1, 50.0, 0.0, 1.0, out var crossPass, currentPassOnly: false), Is.True);
        Assert.That(crossPass.IsCurrentPass, Is.False);
        Assert.That(crossPass.InterpolatedSlope.RollDeg, Is.EqualTo(2.0).Within(1e-4));

        // Current-pass-only query at Pass 1 returns false
        Assert.That(memory.TryQueryAt(8.1, 50.0, 0.0, 1.0, out _, currentPassOnly: true), Is.False);

        // Current-pass-only query at Pass 5 (E = 40.0, N = 80.0 -> roll = 6 deg) succeeds
        Assert.That(memory.TryQueryAt(40.1, 80.0, 0.0, 1.0, out var activePass, currentPassOnly: true), Is.True);
        Assert.That(activePass.IsCurrentPass, Is.True);
        Assert.That(activePass.InterpolatedSlope.RollDeg, Is.EqualTo(6.0).Within(1e-4));
    }

    [Test]
    public void RingBufferEviction_EvictsOldestSamplesCleanlyWithoutStaleHits()
    {
        var memory = new TractorTrackSpatialMemory(new TractorTrackMemoryOptions
        {
            MaxCapacityPoints = 32,
            SampleIntervalM = 1.0
        });

        // Drive 100 m North (101 samples into a 32-slot ring buffer)
        for (int i = 0; i <= 100; i++)
        {
            memory.RecordPose(0.0, i * 1.0, 0.0, 5.0 * DegToRad, 0.0, 100.0, timestampMs: i * 100);
        }

        Assert.That(memory.Count, Is.EqualTo(32));

        // Early point at N = 10 m was evicted
        Assert.That(memory.TryQueryAt(0.0, 10.0, 0.0, 1.5, out _), Is.False);

        // Recent point at N = 95 m is retained and valid
        Assert.That(memory.TryQueryAt(0.0, 95.0, 0.0, 1.5, out var recent), Is.True);
        Assert.That(recent.InterpolatedSlope.RollDeg, Is.EqualTo(5.0).Within(1e-4));
    }
}
