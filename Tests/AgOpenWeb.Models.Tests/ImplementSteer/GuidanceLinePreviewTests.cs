// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Track;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class GuidanceLinePreviewTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void StraightABLine_ProjectAndSample_ExactCrossTrackAndStation()
    {
        // Northbound AB line along E = 10.0
        var preview = GuidanceLinePreview.FromABLine(10.0, 0.0, headingRad: 0.0);
        preview.SetTravelDirection(forward: true);

        // Point 0.45 m to the right (+East) at N = 25.0
        var projRight = preview.Project(10.45, 25.0);
        Assert.That(projRight.SignedCrossTrackM, Is.EqualTo(0.45).Within(1e-9));
        Assert.That(projRight.StationM, Is.EqualTo(25.0).Within(1e-9));
        Assert.That(projRight.CurvatureInvM, Is.EqualTo(0.0).Within(1e-12));

        // Sample 12.5 m ahead along the line
        var ahead = preview.SampleAtTravelStation(projRight.StationM + 12.5);
        Assert.That(ahead.Easting, Is.EqualTo(10.0).Within(1e-9));
        Assert.That(ahead.Northing, Is.EqualTo(37.5).Within(1e-9));
    }

    [Test]
    public void StraightABLine_ReverseTravelDirection_FlipsHeadingAndSignedCrossTrack()
    {
        var track = Track.Track.FromABLine(
            "TestAB",
            new Vec3(0.0, 0.0, 0.0),
            new Vec3(0.0, 100.0, 0.0));
        var preview = GuidanceLinePreview.FromTrack(track);

        // Vehicle heading South (180 deg) -> acquires reverse travel along line
        bool forward = preview.AcquireDirectionFromHeading(0.50, 50.0, Math.PI);
        Assert.That(forward, Is.False);

        // When traveling South, East (+0.50) is to the LEFT of travel (-0.50 cross-track)
        var proj = preview.Project(0.50, 50.0);
        Assert.That(proj.PathHeadingRad, Is.EqualTo(Math.PI).Within(1e-9));
        Assert.That(proj.SignedCrossTrackM, Is.EqualTo(-0.50).Within(1e-9));
    }

    [Test]
    public void CircularTerraceCurve_R40m_HermiteEliminatesChordSagittaAndRecoversExactCurvature()
    {
        // Build R = 40 m clockwise arc centered at (40, 0) from (0, 0, heading North)
        // to (40, 40, heading East), with coarse 2.0 m chord spacing (chord sagitta would be 1.25 cm!)
        const double radiusM = 40.0;
        const double centerE = 40.0;
        const double centerN = 0.0;

        var pts = new List<Vec3>();
        int steps = 32; // ~2.0 m spacing along 62.8 m quarter circle
        for (int i = 0; i <= steps; i++)
        {
            double phi = 0.5 * Math.PI * i / steps;
            double e = centerE - radiusM * Math.Cos(phi);
            double n = centerN + radiusM * Math.Sin(phi);
            pts.Add(new Vec3(e, n, 0.0));
        }

        var preview = GuidanceLinePreview.FromCurve(pts, isClosed: false);
        preview.SetTravelDirection(forward: true);

        // Test midpoint between vertices (worst point for piecewise-linear sagitta!)
        for (int i = 2; i < steps - 2; i++)
        {
            double midPhi = 0.5 * Math.PI * (i + 0.5) / steps;
            double trueCircleE = centerE - radiusM * Math.Cos(midPhi);
            double trueCircleN = centerN + radiusM * Math.Sin(midPhi);

            var proj = preview.Project(trueCircleE, trueCircleN);

            // Cubic Hermite arc interpolation matches the true circle within 0.5 mm (vs 12.5 mm chord error)
            Assert.That(Math.Abs(proj.SignedCrossTrackM), Is.LessThan(0.0005),
                $"Segment {i} midpoint cross-track error ({proj.SignedCrossTrackM * 1000:F3} mm) exceeded 0.5 mm");
            Assert.That(proj.CurvatureInvM, Is.EqualTo(1.0 / radiusM).Within(0.0003));
        }
    }

    [Test]
    public void TractorTrackSlopePreview_UpcomingTerraceBermRecordedByTractor_ResolvedAheadOfImplement()
    {
        var memory = new TractorTrackSpatialMemory();

        // Tractor drives North from N = 0 to N = 20:
        // N in [0, 10] is flat (0 deg roll), N in [10, 20] is a steep +9 deg right side-hill berm
        long ts = 1000;
        for (int i = 0; i <= 80; i++)
        {
            double n = i * 0.25;
            double rollRad = n >= 10.0 ? 9.0 * DegToRad : 0.0;
            memory.RecordPose(0.0, n, headingRad: 0.0, rollRad: rollRad, pitchRad: 0.0, elevationM: 0.0, timestampMs: ts);
            ts += 50;
        }

        // Tractor is currently at N = 16.0 (on the 9 deg berm), while implement is back at N = 6.0 (still on flat).
        // Querying preview at N = 12.0 (where the implement will be ~1.1 s from now, still behind the tractor!)
        var (dzDeFlat, dzDnFlat, usedFlat) = TractorTrackSlopePreview.ResolveWorldGradientAt(
            memory,
            queryEasting: 0.0,
            queryNorthing: 6.5,
            queryHeadingRad: 0.0,
            currentTractorE: 0.0,
            currentTractorN: 16.0,
            currentTractorHeadingRad: 0.0,
            liveTractorDzDe: -Math.Tan(9.0 * DegToRad),
            liveTractorDzDn: 0.0,
            regionalMeanDzDe: -Math.Tan(4.5 * DegToRad),
            regionalMeanDzDn: 0.0);

        var slopeAt65 = GroundSlope.FromGradient(0.0, dzDeFlat, dzDnFlat, 0.0);
        Assert.That(usedFlat, Is.True);
        Assert.That(slopeAt65.RollDeg, Is.EqualTo(0.0).Within(0.05));

        var (dzDeBerm, dzDnBerm, usedBerm) = TractorTrackSlopePreview.ResolveWorldGradientAt(
            memory,
            queryEasting: 0.0,
            queryNorthing: 12.5,
            queryHeadingRad: 0.0,
            currentTractorE: 0.0,
            currentTractorN: 16.0,
            currentTractorHeadingRad: 0.0,
            liveTractorDzDe: 0.0,
            liveTractorDzDn: 0.0,
            regionalMeanDzDe: 0.0,
            regionalMeanDzDn: 0.0);

        var slopeAt125 = GroundSlope.FromGradient(0.0, dzDeBerm, dzDnBerm, 0.0);
        Assert.That(usedBerm, Is.True);
        Assert.That(slopeAt125.RollDeg, Is.EqualTo(9.0).Within(0.10));
    }
}
