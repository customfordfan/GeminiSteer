// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class TractorTrackBufferTests
{
    private const double Tolerance = 1e-4;

    [Test]
    public void TryGetNearestPoint_EmptyBuffer_ReturnsFalse()
    {
        var buffer = new TractorTrackBuffer();

        bool found = buffer.TryGetNearestPoint(0.0, 0.0, out var nearest, out double dist);

        Assert.That(found, Is.False);
        Assert.That(dist, Is.EqualTo(double.MaxValue));
        Assert.That(buffer.Count, Is.EqualTo(0));
    }

    [Test]
    public void AddFix_FiltersSubIntervalSamples()
    {
        var buffer = new TractorTrackBuffer(bufferDistanceM: 50.0, sampleIntervalM: 0.25);

        // First point
        buffer.AddFix(0.0, 0.0, rollRad: 0.05, pitchRad: 0.0, elevationM: 100.0, timestampMs: 1000);
        Assert.That(buffer.Count, Is.EqualTo(1));

        // Sub-sample distance: moved only 0.10 m (less than 0.25 m threshold)
        buffer.AddFix(0.0, 0.10, rollRad: 0.05, pitchRad: 0.0, elevationM: 100.0, timestampMs: 1100);
        Assert.That(buffer.Count, Is.EqualTo(1)); // Should NOT add

        // Moved 0.30 m total (0.20 m from last point + 0.10 m earlier = 0.30 m > 0.25 m from initial point)
        buffer.AddFix(0.0, 0.30, rollRad: 0.06, pitchRad: 0.0, elevationM: 100.0, timestampMs: 1300);
        Assert.That(buffer.Count, Is.EqualTo(2));
    }

    [Test]
    public void AddFix_PrunesPointsBeyondBufferDistance()
    {
        var buffer = new TractorTrackBuffer(bufferDistanceM: 50.0, sampleIntervalM: 0.25);

        // Drive forward 100 meters at 0.25m intervals
        for (int i = 0; i <= 400; i++)
        {
            double n = i * 0.25;
            buffer.AddFix(0.0, n, rollRad: 0.05, pitchRad: 0.0, elevationM: 100.0, timestampMs: 1000 + i * 100);
        }

        // 50m buffer at 0.25m intervals = approximately 200-210 points
        Assert.That(buffer.Count, Is.GreaterThanOrEqualTo(190));
        Assert.That(buffer.Count, Is.LessThanOrEqualTo(220));

        // Oldest point should be roughly at N = 100 - 50 = 50m
        var oldest = buffer.Points[0];
        Assert.That(oldest.Northing, Is.GreaterThanOrEqualTo(48.0));
        Assert.That(oldest.Northing, Is.LessThanOrEqualTo(52.0));
    }

    [Test]
    public void TryGetNearestPoint_ReturnsClosestTrackPoint()
    {
        var buffer = new TractorTrackBuffer(bufferDistanceM: 50.0, sampleIntervalM: 0.25);

        for (int i = 0; i <= 40; i++)
        {
            double n = i * 0.25;
            double roll = (i % 2 == 0) ? 0.04 : 0.05;
            buffer.AddFix(0.0, n, rollRad: roll, pitchRad: 0.0, elevationM: 100.0, timestampMs: 1000 + i * 100);
        }

        // Query point at E = 0.1, N = 5.05 (near i = 20 where N = 5.0)
        bool found = buffer.TryGetNearestPoint(0.1, 5.05, out var nearest, out double distance);

        Assert.That(found, Is.True);
        Assert.That(nearest.Northing, Is.EqualTo(5.0).Within(0.25));
        Assert.That(distance, Is.LessThan(0.15));
    }

    [Test]
    public void Reset_ClearsAllPoints()
    {
        var buffer = new TractorTrackBuffer();
        buffer.AddFix(0.0, 0.0, 0.0, 0.0, 0.0, 1000);
        buffer.AddFix(0.0, 1.0, 0.0, 0.0, 0.0, 2000);

        Assert.That(buffer.Count, Is.EqualTo(2));

        buffer.Reset();
        Assert.That(buffer.Count, Is.EqualTo(0));
    }
}
