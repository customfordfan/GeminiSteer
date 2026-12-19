// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 9c ("Recorded paths") unit, adapter stitching, monotonic projection,
/// closed-loop MPC accuracy (&lt;= 10 cm P95, &lt;= 15 cm entry/exit peak, &lt; 2 ms solve),
/// loop wrap safety, and zero-allocation tests.
/// </summary>
[TestFixture]
public class Phase9cRecordedPathTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double Speed12MphMs = 5.36448;

    // =========================================================================
    // 1. RecordedRoutePreviewAdapter Unit Tests
    // =========================================================================

    [Test]
    public void TryCreate_InvalidOrExhaustedRoute_ReturnsNull()
    {
        Assert.That(RecordedRoutePreviewAdapter.TryCreate(null, null!, 0), Is.Null);
        Assert.That(RecordedRoutePreviewAdapter.TryCreate(null, Array.Empty<Vec3>(), 0), Is.Null);
        Assert.That(RecordedRoutePreviewAdapter.TryCreate(null, new[] { new Vec3(0, 0, 0) }, 0), Is.Null);

        var shortRoute = new[] { new Vec3(0, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 2, 0) };
        Assert.That(RecordedRoutePreviewAdapter.TryCreate(null, shortRoute, routeStartIndex: 2), Is.Null);
        Assert.That(RecordedRoutePreviewAdapter.TryCreate(null, shortRoute, routeStartIndex: 5), Is.Null);
    }

    [Test]
    public void TryCreate_WithDubinsApproachAndOverlappingSeam_TrimsWithoutKinkAndLocksForward()
    {
        var approach = new List<Vec3>();
        for (int i = 0; i <= 20; i++)
        {
            approach.Add(new Vec3(0.0, -10.0 + i * 0.5, 0.0)); // ends at (0, 0) heading North
        }

        // Route begins slightly behind approach end (-0.6 m, -0.2 m) and continues straight North
        var route = new List<Vec3>
        {
            new(0.0, -0.6, 0.0),
            new(0.0, -0.1, 0.0),
            new(0.0, 0.02, 0.0),
            new(0.0, 0.5, 0.0)
        };
        for (int i = 2; i <= 80; i++)
        {
            route.Add(new Vec3(0.0, i * 0.5, 0.0));
        }

        var adapter = RecordedRoutePreviewAdapter.TryCreate(approach, route, routeStartIndex: 0);

        Assert.That(adapter, Is.Not.Null);
        Assert.That(adapter!.HasApproach, Is.True);
        Assert.That(adapter.StartSegmentIndex, Is.EqualTo(0));
        Assert.That(adapter.ApproachEndStationM, Is.EqualTo(10.0).Within(1e-3));
        Assert.That(adapter.RouteStartStationM, Is.EqualTo(10.0).Within(1e-3));
        Assert.That(adapter.Preview.IsDirectionLocked, Is.True);
        Assert.That(adapter.Preview.IsTravelingForward, Is.True);

        // Verify no backward heading reversal kink across the seam
        double prevHeading = adapter.Preview.SampleAtTravelStation(0.2).HeadingRad;
        for (double s = 0.7; s < adapter.TotalLengthM - 0.5; s += 0.5)
        {
            double h = adapter.Preview.SampleAtTravelStation(s).HeadingRad;
            double delta = Math.Abs(ImplementJointGeometry.WrapPi(h - prevHeading));
            Assert.That(delta, Is.LessThan(0.10), $"Unexpected heading kink at station {s:F1} m");
            prevHeading = h;
        }
    }

    [Test]
    public void TryCreate_MidRouteResumeWithoutApproach_IncludesPreStartTailAndMapsStartSegment()
    {
        var route = BuildStraightRoute(lengthM: 100.0, spacingM: 1.0); // 101 points
        int resumeIdx = 50;

        var adapter = RecordedRoutePreviewAdapter.TryCreate(approach: null, route, routeStartIndex: resumeIdx, preStartTailMeters: 18.0);

        Assert.That(adapter, Is.Not.Null);
        Assert.That(adapter!.HasApproach, Is.False);
        Assert.That(adapter.ApproachEndStationM, Is.EqualTo(0.0));
        Assert.That(adapter.StartSegmentIndex, Is.EqualTo(18));
        Assert.That(adapter.RouteStartStationM, Is.EqualTo(18.0).Within(1e-3));
        Assert.That(adapter.TotalLengthM, Is.EqualTo(68.0).Within(1e-3));

        var startSample = adapter.Preview.SampleAtTravelStation(adapter.RouteStartStationM);
        Assert.That(startSample.Northing, Is.EqualTo(50.0).Within(1e-3));
    }

    [Test]
    public void TryCreate_FiltersGpsHoverDuplicatesUnder5Cm()
    {
        var route = new List<Vec3>
        {
            new(0.0, 0.0, 0.0),
            new(0.01, 0.01, 0.0), // 1.4 cm jitter -> dropped
            new(0.02, 0.03, 0.0), // 3.6 cm from (0,0) -> dropped
            new(0.0, 0.50, 0.0),
            new(0.01, 0.52, 0.0), // 2.2 cm jitter -> dropped
            new(0.0, 1.00, 0.0),
            new(0.0, 1.50, 0.0)
        };

        var adapter = RecordedRoutePreviewAdapter.TryCreate(null, route, routeStartIndex: 0);

        Assert.That(adapter, Is.Not.Null);
        Assert.That(adapter!.StitchedPointCount, Is.EqualTo(4));
        Assert.That(adapter.TotalLengthM, Is.EqualTo(1.5).Within(0.02));
    }

    // =========================================================================
    // 2. ProjectMonotonicByDistance Unit Tests
    // =========================================================================

    [Test]
    public void ProjectMonotonicByDistance_ClosedLapWithCoincidentEndpoints_StaysAtStartNeverTripsEnd()
    {
        var loop = BuildRectangularLap(sideM: 50.0, spacingM: 1.0); // ~200 m perimeter, start == end at (0,0)
        var adapter = RecordedRoutePreviewAdapter.TryCreate(null, loop, routeStartIndex: 0)!;

        // Slightly past start heading North, right beside coincident end point
        var proj = adapter.Preview.ProjectMonotonicByDistance(
            easting: 0.05,
            northing: 0.8,
            hintSegmentIndex: 0,
            backMeters: 2.5,
            forwardMeters: 12.0,
            referenceHeadingRad: 0.0);

        Assert.That(proj.SegmentIndex, Is.InRange(0, 2));
        Assert.That(proj.IsPastOpenEnd, Is.False);
        Assert.That(Math.Abs(proj.SignedCrossTrackM), Is.LessThan(0.10));
    }

    [Test]
    public void ProjectMonotonicByDistance_SelfCrossingFigure8_StaysOnActiveBranch()
    {
        // Two orthogonal straight branches crossing at (25, 25):
        // Branch 1: Northbound along x=25 from y=0..50
        // Transition arc curving around back to x=0, y=25 heading East
        // Branch 2: Eastbound along y=25 from x=0..50
        var pts = new List<Vec3>();
        for (double y = 0.0; y <= 50.0; y += 1.0) pts.Add(new Vec3(25.0, y, 0.0));
        double cx = 12.5, cy = 50.0, r = 12.5;
        for (double a = 0; a <= Math.PI; a += 1.0 / r)
            pts.Add(new Vec3(cx + r * Math.Cos(a), cy + r * Math.Sin(a), -a));
        for (double y = 50.0; y >= 25.0; y -= 1.0) pts.Add(new Vec3(0.0, y, Math.PI));
        for (double x = 1.0; x <= 50.0; x += 1.0) pts.Add(new Vec3(x, 25.0, Math.PI * 0.5));

        var preview = GuidanceLinePreview.FromCurve(pts, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        // Query right at the crossing (25, 25) while on the Northbound branch (seg ~25)
        var projNorth = preview.ProjectMonotonicByDistance(25.0, 25.0, hintSegmentIndex: 24, referenceHeadingRad: 0.0);
        Assert.That(Math.Abs(ImplementJointGeometry.WrapPi(projNorth.PathHeadingRad - 0.0)), Is.LessThan(0.20));
        Assert.That(projNorth.SegmentIndex, Is.InRange(22, 28));

        // Query right at the crossing (25, 25) while on the Eastbound branch near end
        int eastHint = pts.Count - 28;
        var projEast = preview.ProjectMonotonicByDistance(25.0, 25.0, hintSegmentIndex: eastHint, referenceHeadingRad: Math.PI * 0.5);
        Assert.That(Math.Abs(ImplementJointGeometry.WrapPi(projEast.PathHeadingRad - Math.PI * 0.5)), Is.LessThan(0.20));
        Assert.That(projEast.SegmentIndex, Is.GreaterThan(eastHint - 5));
    }

    [TestCase(0.10)]
    [TestCase(2.00)]
    public void ProjectMonotonicByDistance_HandlesDenseAndCoarseSpacing(double spacingM)
    {
        var route = BuildStraightRoute(lengthM: 80.0, spacingM: spacingM);
        var preview = GuidanceLinePreview.FromCurve(route, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        int midSeg = (int)Math.Round(30.0 / spacingM);
        var proj = preview.ProjectMonotonicByDistance(0.15, 36.0, hintSegmentIndex: midSeg, backMeters: 2.5, forwardMeters: 12.0, referenceHeadingRad: 0.0);

        Assert.That(proj.ClosestNorthing, Is.EqualTo(36.0).Within(spacingM));
        Assert.That(proj.SignedCrossTrackM, Is.EqualTo(0.15).Within(0.02));
    }

    // =========================================================================
    // 3. Closed-Loop MPC on Recorded Curves, Stitched Approach, Loop & 0-Alloc
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void MpcOnRecordedTerraceCurve_R40m_8DegSideHill4PercentDownhill_Meets10CmP95_15CmPeak_And2MsSolve(
        ImplementLinkageType linkage)
    {
        const double leadM = 45.0;
        const double radiusM = 40.0;
        const double arcDeg = 75.0;
        const double exitM = 45.0;
        double arcLenM = radiusM * arcDeg * DegToRad;

        var route = BuildTerraceCurveRoute(leadM, radiusM, arcDeg, exitM, spacingM: 1.0);
        var adapter = RecordedRoutePreviewAdapter.TryCreate(null, route, routeStartIndex: 0)!;
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var cfg = BuildRigConfig(linkage);
        var chain = new SlidingKinematicChain(cfg);
        var start = adapter.Preview.SampleAtTravelStation(2.0);
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);

        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);
        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        const double dt = 0.05;

        double cmdSteer = 0.0;
        bool initialized = false;
        var errors = new List<double>();
        var solveTimesMs = new List<double>();
        double entryExitPeak = 0.0;

        for (int step = 0; step < 500; step++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tankSlope = linkage == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;
            chain.Step(dt, cmdSteer, Speed12MphMs, ts, islp, tankSlope);

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            estimator.Update(tf, imf, cmdSteer, terrainMap: null);
            if (!estimator.Current.IsValid) continue;

            if (!initialized)
            {
                mpc.BeginRecordedRouteAcquisition(estimator.Current, adapter.Preview, adapter.StartSegmentIndex);
                initialized = true;
            }

            var res = mpc.Solve(estimator.Current, adapter.Preview, dt, estimator.TrackMemory, terrainMap: null, isTurnPath: false, useMonotonicProjection: true);
            Assert.That(res.IsValid, Is.True, $"[{linkage}] Solver fault at step {step}: {res.SafetyReason}");
            if (res.IsAtEndOfTrack) break;

            cmdSteer = res.CommandedSteerAngleDeg;

            if (step >= 110) // after 5.5 s settle (past Tier-1 JIT warmup)
            {
                solveTimesMs.Add(res.SolveTimeMs);
                var wpProj = adapter.Preview.ProjectMonotonicByDistance(
                    chain.State.WorkingPointE, chain.State.WorkingPointN, mpc.LastTractorSegmentHint,
                    backMeters: 16.0, forwardMeters: 8.0, referenceHeadingRad: chain.State.WorkingPointHeadingRad);
                double absErr = Math.Abs(wpProj.SignedCrossTrackM);
                errors.Add(absErr);

                if (Math.Abs(wpProj.StationM - leadM) <= 10.0 || Math.Abs(wpProj.StationM - (leadM + arcLenM)) <= 10.0)
                {
                    entryExitPeak = Math.Max(entryExitPeak, absErr);
                }
            }
        }

        double p95 = Percentile(errors, 0.95);
        double meanSolveMs = solveTimesMs.Average();
        double p99SolveMs = Percentile(solveTimesMs, 0.99);
        Assert.That(errors.Count, Is.GreaterThan(100));
        Assert.That(p95, Is.LessThanOrEqualTo(0.100), $"[{linkage}] Recorded terrace curve P95 {p95 * 100:F2} cm > 10.0 cm");
        Assert.That(entryExitPeak, Is.LessThanOrEqualTo(0.150), $"[{linkage}] Recorded terrace curve entry/exit peak {entryExitPeak * 100:F2} cm > 15.0 cm");
        Assert.That(meanSolveMs, Is.LessThan(2.0), $"[{linkage}] Mean solve time {meanSolveMs:F3} ms exceeded 2.0 ms");
        Assert.That(p99SolveMs, Is.LessThan(2.0), $"[{linkage}] P99 solve time {p99SolveMs:F3} ms exceeded 2.0 ms");
    }

    [Test]
    public void MpcOnStitchedApproachInto8DegSideHillRoute_HandsOverSmoothlyAndSettlesWithin5Cm()
    {
        var approach = new List<Vec3>();
        for (double y = -12.0; y <= 0.0; y += 0.5) approach.Add(new Vec3(0.0, y, 0.0));
        var route = BuildStraightRoute(lengthM: 120.0, spacingM: 0.5);
        var adapter = RecordedRoutePreviewAdapter.TryCreate(approach, route, routeStartIndex: 0)!;

        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = 0.0, RidgeHeightM = 0.0 };
        var cfg = BuildRigConfig(ImplementLinkageType.Trailing);
        var chain = new SlidingKinematicChain(cfg);
        chain.Reset(0.35, -11.0, 0.0);

        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);
        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        double cmdSteer = 0.0;
        bool initialized = false;
        var settledErrors = new List<double>();

        for (int step = 0; step < 360; step++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, Speed12MphMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            estimator.Update(tf, imf, cmdSteer, terrainMap: null);
            if (!estimator.Current.IsValid) continue;

            if (!initialized)
            {
                mpc.BeginRecordedRouteAcquisition(estimator.Current, adapter.Preview, adapter.StartSegmentIndex);
                initialized = true;
            }

            var res = mpc.Solve(estimator.Current, adapter.Preview, 0.05, estimator.TrackMemory, isTurnPath: false, useMonotonicProjection: true);
            Assert.That(res.IsValid, Is.True);
            Assert.That(res.IsAtEndOfTrack, Is.False);
            cmdSteer = res.CommandedSteerAngleDeg;

            if (chain.State.WorkingPointN > 25.0)
            {
                settledErrors.Add(Math.Abs(chain.State.WorkingPointE));
            }
        }

        Assert.That(settledErrors.Count, Is.GreaterThan(80));
        Assert.That(Percentile(settledErrors, 0.95), Is.LessThanOrEqualTo(0.050));
    }

    [Test]
    public void MpcOnClosedLoopRecordedPath_DrivesFullPerimeterAndStopsOnlyAtTrueEnd()
    {
        // Rounded rectangle perimeter so normal tractor steering tracks every corner smoothly
        var loop = BuildRoundedLapRoute(straightLenM: 50.0, cornerRadiusM: 16.0, spacingM: 1.0);
        var adapter = RecordedRoutePreviewAdapter.TryCreate(null, loop, routeStartIndex: 0)!;

        var cfg = BuildRigConfig(ImplementLinkageType.RearMounted);
        var chain = new SlidingKinematicChain(cfg);
        var start = adapter.Preview.SampleAtTravelStation(1.0);
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);

        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);
        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        double cmdSteer = 0.0;
        bool initialized = false;
        double maxStationReached = 0.0;
        bool hitEnd = false;

        for (int step = 0; step < 2600; step++)
        {
            chain.Step(0.05, cmdSteer, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            estimator.Update(tf, imf, cmdSteer, terrainMap: null);
            if (!estimator.Current.IsValid) continue;

            if (!initialized)
            {
                mpc.BeginRecordedRouteAcquisition(estimator.Current, adapter.Preview, adapter.StartSegmentIndex);
                initialized = true;
            }

            var res = mpc.Solve(estimator.Current, adapter.Preview, 0.05, estimator.TrackMemory, isTurnPath: false, useMonotonicProjection: true);
            Assert.That(res.IsValid, Is.True);
            double curStation = adapter.Preview.GetSegmentStartStationM(mpc.LastTractorSegmentHint);
            maxStationReached = Math.Max(maxStationReached, curStation);

            if (res.IsAtEndOfTrack)
            {
                hitEnd = true;
                break;
            }

            cmdSteer = res.CommandedSteerAngleDeg;
        }

        Assert.That(hitEnd, Is.True, "Expected closed-loop recorded route to terminate at its true end");
        Assert.That(maxStationReached, Is.GreaterThan(adapter.TotalLengthM * 0.96),
            $"Expected full perimeter traversal before end trigger (reached {maxStationReached:F1}/{adapter.TotalLengthM:F1} m)");
    }

    [Test]
    public void SolveRecordedRoute_SteadyState_AllocatesZeroHeapBytes()
    {
        var route = BuildTerraceCurveRoute(40.0, 40.0, 75.0, 40.0, spacingM: 1.0);
        var adapter = RecordedRoutePreviewAdapter.TryCreate(null, route, routeStartIndex: 0)!;
        var cfg = BuildRigConfig(ImplementLinkageType.TowBetweenTractor);
        var chain = new SlidingKinematicChain(cfg);
        chain.Reset(0.0, 4.0, 0.0);

        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);
        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 50);

        const int total = 120;
        var tFixes = new SimulatedReceiverFix[total];
        var iFixes = new SimulatedReceiverFix[total];
        for (int i = 0; i < total; i++)
        {
            chain.Step(0.02, 0.0, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            tFixes[i] = tf;
            iFixes[i] = imf!.Value;
        }

        for (int i = 0; i < 60; i++)
        {
            estimator.Update(tFixes[i], iFixes[i], 0.0, terrainMap: null);
            if (i == 0) mpc.BeginRecordedRouteAcquisition(estimator.Current, adapter.Preview, 0);
            mpc.Solve(estimator.Current, adapter.Preview, 0.02, estimator.TrackMemory, isTurnPath: false, useMonotonicProjection: true);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 60; i < 110; i++)
        {
            estimator.Update(tFixes[i], iFixes[i], 0.0, terrainMap: null);
            mpc.Solve(estimator.Current, adapter.Preview, 0.02, estimator.TrackMemory, isTurnPath: false, useMonotonicProjection: true);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(after - before, Is.EqualTo(0), $"Expected 0 B allocated during recorded-route MPC steady state, got {after - before} B");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static KinematicChainConfig BuildRigConfig(ImplementLinkageType linkage) => new()
    {
        LinkageType = linkage,
        Wheelbase = 2.90,
        TractorHitchLength = linkage == ImplementLinkageType.RearMounted ? 1.80 : 1.10,
        FrontHitchLength = linkage == ImplementLinkageType.FrontMounted ? 2.80 : 2.40,
        TractorAntennaPivot = 1.00,
        TractorAntennaOffset = 0.0,
        TractorAntennaHeight = 3.10,
        MaxSteerAngleDeg = 38.0,
        ImplementHitchLength = linkage == ImplementLinkageType.TowBetweenTractor ? 3.20 : 3.60,
        ToolToPivot = 0.50,
        ImplementOffset = 0.0,
        WorkingWidth = 8.0,
        ImplementAntennaBehindAxle = 0.0,
        ImplementAntennaOffset = 0.0,
        ImplementAntennaHeight = 2.00,
        TankHitchLength = 2.60,
        TankRearHitch = 1.10
    };

    private static List<Vec3> BuildStraightRoute(double lengthM, double spacingM)
    {
        var pts = new List<Vec3>();
        for (double y = 0.0; y <= lengthM + 1e-6; y += spacingM)
        {
            pts.Add(new Vec3(0.0, y, 0.0));
        }
        return pts;
    }

    private static List<Vec3> BuildTerraceCurveRoute(double leadM, double radiusM, double arcDeg, double exitM, double spacingM)
    {
        var pts = new List<Vec3>();
        for (double y = 0.0; y < leadM; y += spacingM)
        {
            pts.Add(new Vec3(0.0, y, 0.0));
        }

        double arcRad = arcDeg * DegToRad;
        double dAng = spacingM / radiusM;
        for (double a = 0.0; a < arcRad; a += dAng)
        {
            pts.Add(new Vec3(radiusM - radiusM * Math.Cos(a), leadM + radiusM * Math.Sin(a), a));
        }

        double endE = radiusM - radiusM * Math.Cos(arcRad);
        double endN = leadM + radiusM * Math.Sin(arcRad);
        double sinH = Math.Sin(arcRad);
        double cosH = Math.Cos(arcRad);
        for (double d = 0.0; d <= exitM; d += spacingM)
        {
            pts.Add(new Vec3(endE + d * sinH, endN + d * cosH, arcRad));
        }
        return pts;
    }

    private static List<Vec3> BuildRectangularLap(double sideM, double spacingM)
    {
        var pts = new List<Vec3>();
        for (double y = 0.0; y < sideM; y += spacingM) pts.Add(new Vec3(0.0, y, 0.0));
        for (double x = 0.0; x < sideM; x += spacingM) pts.Add(new Vec3(x, sideM, Math.PI * 0.5));
        for (double y = sideM; y > 0.0; y -= spacingM) pts.Add(new Vec3(sideM, y, Math.PI));
        for (double x = sideM; x >= 0.0; x -= spacingM) pts.Add(new Vec3(x, 0.0, 1.5 * Math.PI));
        return pts;
    }

    private static List<Vec3> BuildRoundedLapRoute(double straightLenM, double cornerRadiusM, double spacingM)
    {
        var pts = new List<Vec3>();
        double x = 0.0, y = 0.0, h = 0.0;
        void AddLine(double len)
        {
            int steps = Math.Max(1, (int)Math.Round(len / spacingM));
            for (int i = 0; i < steps; i++)
            {
                pts.Add(new Vec3(x, y, h));
                x += (len / steps) * Math.Sin(h);
                y += (len / steps) * Math.Cos(h);
            }
        }
        void AddRightTurn()
        {
            double cx = x + cornerRadiusM * Math.Cos(h);
            double cy = y - cornerRadiusM * Math.Sin(h);
            double startPhi = Math.Atan2(x - cx, y - cy);
            int steps = Math.Max(4, (int)Math.Round((cornerRadiusM * Math.PI * 0.5) / spacingM));
            for (int i = 0; i < steps; i++)
            {
                double frac = (double)i / steps;
                double phi = startPhi + frac * Math.PI * 0.5;
                pts.Add(new Vec3(cx + cornerRadiusM * Math.Sin(phi), cy + cornerRadiusM * Math.Cos(phi), h + frac * Math.PI * 0.5));
            }
            h += Math.PI * 0.5;
            double endPhi = startPhi + Math.PI * 0.5;
            x = cx + cornerRadiusM * Math.Sin(endPhi);
            y = cy + cornerRadiusM * Math.Cos(endPhi);
        }

        AddLine(straightLenM);
        AddRightTurn();
        AddLine(straightLenM);
        AddRightTurn();
        AddLine(straightLenM);
        AddRightTurn();
        AddLine(straightLenM);
        AddRightTurn();
        pts.Add(new Vec3(0.0, 0.0, 0.0));
        return pts;
    }

    private static double Percentile(List<double> values, double q)
    {
        values.Sort();
        int idx = Math.Clamp((int)Math.Ceiling(q * values.Count) - 1, 0, values.Count - 1);
        return values[idx];
    }
}
