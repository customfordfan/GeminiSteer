// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 9b ("Implement-aware U-turns &amp; S-turns beside fence") unit, closed-loop MPC,
/// clearance, latency (&lt; 2 ms), and zero-allocation test suite.
/// </summary>
[TestFixture]
public class Phase9bUTurnAndSTurnTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;

    // =========================================================================
    // 1. Fence-Safe S-Turn Geometry Tests
    // =========================================================================

    [TestCase(true, 8.0, 6.0)]
    [TestCase(false, 8.0, 6.0)]
    [TestCase(true, 10.0, 6.0)]
    [TestCase(false, 10.0, 12.0)]
    [TestCase(true, 12.0, 8.0)]
    [TestCase(false, 12.0, 18.0)]
    public void BuildFenceSafeSTurn_LandsExactlyOnTargetPass_WithZeroOutwardKick_AndDepthR(
        bool turnRight, double radius, double lateral)
    {
        var start = new Vec3(10.0, 20.0, 0.0);
        double theta = 0.25; // rotated heading verifies full 2D frame invariance
        var pts = SagittaTurnGeometry.BuildFenceSafeSTurn(start, theta, turnRight, radius, lateral);

        Assert.That(pts.Count, Is.GreaterThan(10));

        double s = turnRight ? 1.0 : -1.0;
        double fE = Math.Sin(theta);
        double fN = Math.Cos(theta);
        double uE = s * Math.Cos(theta);
        double uN = s * (-Math.Sin(theta));

        // Starts at start pose
        Assert.That(pts[0].Easting, Is.EqualTo(start.Easting).Within(1e-6));
        Assert.That(pts[0].Northing, Is.EqualTo(start.Northing).Within(1e-6));
        Assert.That(ImplementJointGeometry.WrapPi(pts[0].Heading - theta), Is.EqualTo(0.0).Within(1e-6));

        // Exact landing coordinates and heading reversal
        double alpha = Math.Acos(lateral / (2.0 * radius));
        double expectedEndE = start.Easting + lateral * uE - 2.0 * radius * Math.Sin(alpha) * fE;
        double expectedEndN = start.Northing + lateral * uN - 2.0 * radius * Math.Sin(alpha) * fN;
        Assert.That(pts[^1].Easting, Is.EqualTo(expectedEndE).Within(1e-4));
        Assert.That(pts[^1].Northing, Is.EqualTo(expectedEndN).Within(1e-4));
        Assert.That(Math.Abs(ImplementJointGeometry.WrapPi(pts[^1].Heading - (theta + Math.PI))), Is.LessThan(1e-4));

        // Zero outward kick toward side fence (-u) and headland depth exactly R
        double minU = double.PositiveInfinity;
        double maxF = double.NegativeInfinity;
        double maxSegStepRad = 0.0;
        double prevSegDir = double.NaN;

        for (int i = 0; i < pts.Count; i++)
        {
            double de = pts[i].Easting - start.Easting;
            double dn = pts[i].Northing - start.Northing;
            double projU = de * uE + dn * uN;
            double projF = de * fE + dn * fN;
            if (projU < minU) minU = projU;
            if (projF > maxF) maxF = projF;

            if (i > 0)
            {
                double segDir = Math.Atan2(pts[i].Easting - pts[i - 1].Easting, pts[i].Northing - pts[i - 1].Northing);
                if (!double.IsNaN(prevSegDir))
                {
                    maxSegStepRad = Math.Max(maxSegStepRad, Math.Abs(ImplementJointGeometry.WrapPi(segDir - prevSegDir)));
                }
                prevSegDir = segDir;
            }
        }

        Assert.That(minU, Is.GreaterThanOrEqualTo(-1e-9), "Fence-safe S-turn must never kick outward toward the fence");
        Assert.That(maxF, Is.LessThanOrEqualTo(radius + 1e-6), "Fence-safe S-turn headland depth must not exceed R");
        Assert.That(maxSegStepRad, Is.LessThan(0.15), "C1 tangent continuity across arc inflection must be smooth");
    }

    [Test]
    public void BuildFenceSafeSTurn_RejectsInvalidInputs()
    {
        var start = new Vec3(0, 0, 0);
        Assert.That(SagittaTurnGeometry.BuildFenceSafeSTurn(start, 0, true, 0, 6), Is.Empty);
        Assert.That(SagittaTurnGeometry.BuildFenceSafeSTurn(start, 0, true, 8, 0), Is.Empty);
        Assert.That(SagittaTurnGeometry.BuildFenceSafeSTurn(start, 0, true, 8, 16), Is.Empty);
        Assert.That(SagittaTurnGeometry.BuildFenceSafeSTurn(start, 0, true, 8, 20), Is.Empty);
    }

    // =========================================================================
    // 2. ImplementSweptPath TBT TankRearHitchLength & ImplementTurnClearance
    // =========================================================================

    [Test]
    public void ImplementSweptPath_TbtIncludesTankRearHitchLength()
    {
        var arc = BuildTurnWithLegs(radius: 10.0, lateral: 20.0, turnRight: true, entryLen: 15.0, exitLen: 15.0, useSTurn: false);

        var geomZeroRear = new ToolGeometry(
            ToolMount.TBT, Width: 6.0, Offset: 0.0, AttachX: -1.1,
            TrailingHitchLength: 3.2, TrailingToolToPivotLength: 0.5,
            TankTrailingHitchLength: 2.6, Length: 0.5, TankRearHitchLength: 0.0);

        var geomWithRear = geomZeroRear with { TankRearHitchLength = 2.0 };

        var sweptZero = ImplementSweptPath.Compute(arc, geomZeroRear);
        var sweptWith = ImplementSweptPath.Compute(arc, geomWithRear);

        // A rigid rear drawbar extending behind the tank axle swings outward on a turn
        // (R_hitch2 = sqrt(R_tank^2 + TankRearHitchLength^2)), so the trailing tool tracks
        // measurably further outside than when TankRearHitchLength = 0.
        var center = new Vec2(10.0, 15.0);
        double minRadiusZero = sweptZero.ToolCenter.Min(p => Math.Sqrt((p.Easting - center.Easting) * (p.Easting - center.Easting) + (p.Northing - center.Northing) * (p.Northing - center.Northing)));
        double minRadiusWith = sweptWith.ToolCenter.Min(p => Math.Sqrt((p.Easting - center.Easting) * (p.Easting - center.Easting) + (p.Northing - center.Northing) * (p.Northing - center.Northing)));

        Assert.That(minRadiusWith, Is.GreaterThan(minRadiusZero + 0.08),
            "Non-zero TankRearHitchLength must change TBT rear-drawbar overhang swing and tool path radius");
    }

    [Test]
    public void ImplementTurnClearance_PassiveSteerDetectsTractorOutwardSwingIntoFence()
    {
        // Right semicircle at R = 10 m starting at (0, 0) heading North, so arc apex is at (10, 10).
        var arc = BuildTurnWithLegs(radius: 10.0, lateral: 20.0, turnRight: true, entryLen: 10.0, exitLen: 10.0, useSTurn: false);
        var geom = new ToolGeometry(
            ToolMount.Trailing, Width: 4.0, Offset: 0.0, AttachX: -1.1,
            TrailingHitchLength: 4.0, TrailingToolToPivotLength: 0.5,
            TankTrailingHitchLength: 0.0, Length: 0.5, TankRearHitchLength: 0.0);

        // Put a hard north fence 3.0 m past the arc apex (y = 23.0):
        // tractor-only swept path has implement half-width 2.0 m (+ 0.5 m margin) -> CLEARS!
        // passive-steer keeps working point on the arc and swings tractor outward ~1.3+ m plus nose -> INTRUDES!
        var outer = new List<Vec2>
        {
            new(-30, -30), new(50, -30), new(50, 23.0), new(-30, 23.0)
        };

        var tractorOnly = ImplementTurnClearance.Evaluate(
            arc, geom, trackWidthM: 2.2, wheelbaseM: 2.9, passiveSteerEnabled: false,
            hardOuterPolygon: outer, innerObstaclePolygons: null, marginM: 0.5);

        var passiveSteer = ImplementTurnClearance.Evaluate(
            arc, geom, trackWidthM: 2.2, wheelbaseM: 2.9, passiveSteerEnabled: true,
            hardOuterPolygon: outer, innerObstaclePolygons: null, marginM: 0.5);

        Assert.That(tractorOnly.IsClear, Is.True, "Tractor-only swept path should clear north fence at y=23");
        Assert.That(passiveSteer.IsClear, Is.False, "Passive-steer must detect tractor outward swing into north fence");
        Assert.That(passiveSteer.ViolatedOuter, Is.True);
        Assert.That(passiveSteer.OuterIntrusionM, Is.GreaterThan(0.0));
    }

    [Test]
    public void ImplementTurnClearance_DetectsInnerNonDriveThroughObstacleIntrusion()
    {
        var arc = BuildTurnWithLegs(radius: 10.0, lateral: 20.0, turnRight: true, entryLen: 10.0, exitLen: 10.0, useSTurn: false);
        var geom = new ToolGeometry(
            ToolMount.RearFixed, Width: 6.0, Offset: 0.0, AttachX: -1.8,
            TrailingHitchLength: 0.0, TrailingToolToPivotLength: 0.0,
            TankTrailingHitchLength: 0.0, Length: 0.8);

        var outer = new List<Vec2> { new(-40, -40), new(60, -40), new(60, 60), new(-40, 60) };
        var obstacle = new List<Vec2> { new(8.0, 17.0), new(12.0, 17.0), new(12.0, 21.0), new(8.0, 21.0) };

        var res = ImplementTurnClearance.Evaluate(
            arc, geom, trackWidthM: 2.2, wheelbaseM: 2.9, passiveSteerEnabled: true,
            hardOuterPolygon: outer, innerObstaclePolygons: new[] { obstacle }, marginM: 0.5);

        Assert.That(res.IsClear, Is.False);
        Assert.That(res.ViolatedOuter, Is.False);
        Assert.That(res.ViolatedInnerObstacle, Is.True);
        Assert.That(res.InnerIntrusionM, Is.GreaterThan(0.5));
    }

    // =========================================================================
    // 3. GuidanceLinePreview Monotonic Projection on Close / Crossing Turns
    // =========================================================================

    [Test]
    public void GuidanceLinePreview_ProjectMonotonic_NeverSnapsToOppositeLegOnSTurn()
    {
        var sTurn = BuildTurnWithLegs(radius: 10.0, lateral: 6.0, turnRight: true, entryLen: 20.0, exitLen: 20.0, useSTurn: true);
        var preview = GuidanceLinePreview.FromCurve(sTurn, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        // Start near the entry leg heading North; even if offset laterally toward the exit leg (x = 4.5 m),
        // heading-aware + monotonic projection must stay on the Northbound entry leg (heading ~0, NOT ~pi).
        var initial = preview.ProjectHeadingAware(4.5, 10.0, referenceHeadingRad: 0.0);
        Assert.That(Math.Abs(ImplementJointGeometry.WrapPi(initial.PathHeadingRad - 0.0)), Is.LessThan(0.15));

        int prevSeg = initial.SegmentIndex;
        for (int i = 0; i < sTurn.Count; i += 2)
        {
            var pt = sTurn[i];
            if (i < initial.SegmentIndex) continue;
            var proj = preview.ProjectMonotonic(pt.Easting, pt.Northing, prevSeg, backWindowSegments: 2, forwardWindowSegments: 14, referenceHeadingRad: pt.Heading);
            Assert.That(proj.SegmentIndex, Is.GreaterThanOrEqualTo(prevSeg - 2));
            Assert.That(Math.Abs(proj.SignedCrossTrackM), Is.LessThan(0.05));
            prevSeg = Math.Max(prevSeg, proj.SegmentIndex);
        }
    }

    [Test]
    public void GuidanceLinePreview_ProjectMonotonic_NeverSnapsToExitLegOnOmega()
    {
        var omega = new List<Vec3>();
        for (int y = 0; y <= 15; y++) omega.Add(new Vec3(0.0, y, 0.0));
        // Tight bulb heading right and looping tightly back to x = 4.0 southbound
        double cx = 2.0, cy = 20.0, r = 9.0;
        double startAng = Math.Atan2(-2.0, -5.0);
        for (int i = 0; i <= 40; i++)
        {
            double ang = startAng - (2.0 * Math.PI - 0.8) * i / 40.0;
            double e = cx + r * Math.Cos(ang);
            double n = cy + r * Math.Sin(ang);
            omega.Add(new Vec3(e, n, 0.0));
        }
        for (int y = 15; y >= 0; y--) omega.Add(new Vec3(4.0, y, Math.PI));

        var preview = GuidanceLinePreview.FromCurve(omega, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        // Query close to the opposite exit leg with North heading -> must stay on entry leg!
        var pEntry = preview.ProjectHeadingAware(2.8, 8.0, referenceHeadingRad: 0.0);
        Assert.That(Math.Abs(ImplementJointGeometry.WrapPi(pEntry.PathHeadingRad - 0.0)), Is.LessThan(0.25));
    }

    // =========================================================================
    // 4. Closed-Loop MPC U-Turn & S-Turn Accuracy Across All 4 Linkage Types
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 0.0, false)]
    [TestCase(ImplementLinkageType.RearMounted, 0.0, false)]
    [TestCase(ImplementLinkageType.Trailing, 0.0, false)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 0.0, false)]
    [TestCase(ImplementLinkageType.FrontMounted, 8.0, false)]
    [TestCase(ImplementLinkageType.RearMounted, 8.0, false)]
    [TestCase(ImplementLinkageType.Trailing, 8.0, false)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 8.0, false)]
    [TestCase(ImplementLinkageType.FrontMounted, 0.0, true)]
    [TestCase(ImplementLinkageType.RearMounted, 0.0, true)]
    [TestCase(ImplementLinkageType.Trailing, 0.0, true)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 0.0, true)]
    [TestCase(ImplementLinkageType.FrontMounted, 8.0, true)]
    [TestCase(ImplementLinkageType.RearMounted, 8.0, true)]
    [TestCase(ImplementLinkageType.Trailing, 8.0, true)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 8.0, true)]
    public void ClosedLoopMpc_TurnTracking_AllLinkages_FlatAndSideHill_Within20Cm(
        ImplementLinkageType linkage, double sideHillDeg, bool useSTurn)
    {
        var cfg = CreateConfig(linkage);
        double radius = useSTurn ? 12.0 : 12.0;
        double lateral = useSTurn ? 8.0 : 16.0;
        double entryLen = 28.0;
        double settlePrefix = sideHillDeg > 0.0 ? 22.0 : 0.0;
        double fullEntryLen = entryLen + settlePrefix;
        double exitLen = 30.0;
        double speedMs = linkage == ImplementLinkageType.TowBetweenTractor ? 2.5 : 3.0;
        double dt = 0.05; // 20 Hz

        var turnPts = BuildTurnWithLegs(radius, lateral, turnRight: true, fullEntryLen, exitLen, useSTurn);
        var path = GuidanceLinePreview.FromCurve(turnPts, isClosed: false);
        path.SetTravelDirection(forward: true, lockDirection: true);

        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = sideHillDeg, DownhillGradeRatio = 0.0, RidgeHeightM = 0.0 };
        var chain = new SlidingKinematicChain(cfg);
        chain.Reset(0.0, 4.0, 0.0);
        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);

        var seedSim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        double cmdSteer = 0.0;
        bool initialized = false;
        double peakWpErr = 0.0;
        double peakErrStation = 0.0;
        double peakTurnArcErr = 0.0;
        double maxHitchDeg = 0.0;
        var exitErrors = new List<double>();
        int prevSeg = 0;

        for (int step = 0; step < 2200; step++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteer, speedMs, ts, islp);
            var (tFix, iFix) = seedSim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tFix, iFix, commandedSteerAngleDeg: cmdSteer, terrainMap: terrain);

            if (!initialized && step >= 2)
            {
                mpc.BeginTurnTracking(snap, path);
                initialized = true;
            }
            if (!initialized) continue;

            var res = mpc.Solve(snap, path, dt, trackMemory: estimator.TrackMemory, terrainMap: terrain, isTurnPath: true);
            Assert.That(res.IsValid, Is.True, $"[{linkage} hill={sideHillDeg} sTurn={useSTurn}] Invalid solve at step {step}: {res.SafetyReason}");
            Assert.That(res.ShouldDisengageAutoSteer, Is.False);
            cmdSteer = res.CommandedSteerAngleDeg;

            var wpProj = path.ProjectMonotonic(chain.State.WorkingPointE, chain.State.WorkingPointN, prevSeg, backWindowSegments: 2, forwardWindowSegments: 14, referenceHeadingRad: chain.State.ImplementHeadingRad);
            prevSeg = Math.Max(prevSeg, wpProj.SegmentIndex);
            double absErr = Math.Abs(wpProj.SignedCrossTrackM);
            if (wpProj.StationM >= settlePrefix)
            {
                if (absErr > peakWpErr)
                {
                    peakWpErr = absErr;
                    peakErrStation = wpProj.StationM - settlePrefix;
                }
            }
            if (wpProj.StationM >= fullEntryLen - 2.0)
            {
                peakTurnArcErr = Math.Max(peakTurnArcErr, absErr);
            }

            if (linkage == ImplementLinkageType.Trailing)
            {
                double j1 = Math.Abs(ImplementJointGeometry.WrapPi(chain.State.TractorHeadingRad - chain.State.ImplementHeadingRad)) * RadToDeg;
                maxHitchDeg = Math.Max(maxHitchDeg, j1);
            }
            else if (linkage == ImplementLinkageType.TowBetweenTractor)
            {
                double j1 = Math.Abs(ImplementJointGeometry.WrapPi(chain.State.TractorHeadingRad - chain.State.TankHeadingRad)) * RadToDeg;
                double j2 = Math.Abs(ImplementJointGeometry.WrapPi(chain.State.TankHeadingRad - chain.State.ImplementHeadingRad)) * RadToDeg;
                maxHitchDeg = Math.Max(maxHitchDeg, Math.Max(j1, j2));
            }

            if (res.IsAtEndOfTrack)
            {
                exitErrors.Add(absErr);
                break;
            }
            if (wpProj.StationM >= path.TotalLengthM - 10.0)
            {
                exitErrors.Add(absErr);
            }
        }

        TestContext.Out.WriteLine($"[{linkage} hill={sideHillDeg:F0}° sTurn={useSTurn}] peakWpErr={peakWpErr * 100:F2} cm (at s={peakErrStation:F1} m, entry={entryLen:F1} m), peakTurnArcErr={peakTurnArcErr * 100:F2} cm, exitErr={(exitErrors.Count > 0 ? exitErrors[^1] * 100 : -1):F2} cm, maxHitch={maxHitchDeg:F1}°");

        Assert.That(exitErrors.Count, Is.GreaterThan(0), $"[{linkage}] Did not complete turn");
        Assert.That(peakWpErr, Is.LessThanOrEqualTo(0.20),
            $"[{linkage} hill={sideHillDeg}° sTurn={useSTurn}] Peak working-point turn error {peakWpErr * 100:F2} cm exceeded 20.0 cm");
        Assert.That(exitErrors[^1], Is.LessThanOrEqualTo(0.10),
            $"[{linkage} hill={sideHillDeg}° sTurn={useSTurn}] Exit landing error {exitErrors[^1] * 100:F2} cm exceeded 10.0 cm");
        Assert.That(maxHitchDeg, Is.LessThanOrEqualTo(55.0),
            $"[{linkage}] Hitch angle {maxHitchDeg:F1}° exceeded 55° jackknife limit");
    }

    // =========================================================================
    // 5. Release Latency (< 2 ms) & Zero-Allocation Gate
    // =========================================================================

    [Test]
    [Category("HotPath")]
    public void Gate_TurnSolve_LatencyUnder2Ms_AndZeroHeapAllocation()
    {
        var cfg = CreateConfig(ImplementLinkageType.TowBetweenTractor);
        var turnPts = BuildTurnWithLegs(radius: 12.0, lateral: 8.0, turnRight: true, entryLen: 24.0, exitLen: 24.0, useSTurn: true);
        var path = GuidanceLinePreview.FromCurve(turnPts, isClosed: false);
        path.SetTravelDirection(forward: true, lockDirection: true);

        var chain = new SlidingKinematicChain(cfg);
        chain.Reset(0.0, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 50);
        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);

        var (tf0, if0) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        var snap = estimator.Update(tf0, if0, 0.0, terrainMap: FlatTerrainSurface.Instance);
        mpc.BeginTurnTracking(snap, path);

        // Warm up JIT & internal caches
        double cmd = 0.0;
        for (int i = 0; i < 40; i++)
        {
            chain.Step(0.02, cmd, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            snap = estimator.Update(tf, imf, cmd, terrainMap: FlatTerrainSurface.Instance);
            var w = mpc.Solve(snap, path, 0.02, trackMemory: estimator.TrackMemory, isTurnPath: true);
            cmd = w.CommandedSteerAngleDeg;
        }

        const int measureCount = 120;
        var timesMs = new double[measureCount];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < measureCount; i++)
        {
            var r = mpc.Solve(snap, path, 0.02, trackMemory: estimator.TrackMemory, isTurnPath: true);
            timesMs[i] = r.SolveTimeMs;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Array.Sort(timesMs);
        double meanMs = timesMs.Average();
        double p95Ms = timesMs[(int)(measureCount * 0.95)];
        double maxMs = timesMs[^1];
        TestContext.Out.WriteLine($"[Phase9b TBT TurnSolve] mean={meanMs:F3} ms, p95={p95Ms:F3} ms, max={maxMs:F3} ms, alloc={allocAfter - allocBefore} B");

        Assert.That(allocAfter - allocBefore, Is.EqualTo(0), "Turn MPC solve must allocate 0 bytes in steady state");
#if !DEBUG
        Assert.That(meanMs, Is.LessThan(2.0), $"Mean turn MPC solve {meanMs:F3} ms exceeded 2.0 ms");
        Assert.That(p95Ms, Is.LessThan(2.0), $"P95 turn MPC solve {p95Ms:F3} ms exceeded 2.0 ms");
        Assert.That(maxMs, Is.LessThan(2.0), $"Max turn MPC solve {maxMs:F3} ms exceeded 2.0 ms");
#endif
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static KinematicChainConfig CreateConfig(ImplementLinkageType linkage) => linkage switch
    {
        ImplementLinkageType.FrontMounted => new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.FrontMounted,
            Wheelbase = 2.90,
            FrontHitchLength = 2.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 8.0
        },
        ImplementLinkageType.RearMounted => new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.RearMounted,
            Wheelbase = 2.90,
            TractorHitchLength = 1.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 8.0
        },
        ImplementLinkageType.Trailing => new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            Wheelbase = 2.90,
            TractorHitchLength = 1.10,
            ImplementHitchLength = 3.60,
            ToolToPivot = 0.50,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 8.0
        },
        _ => new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.TowBetweenTractor,
            Wheelbase = 2.90,
            TractorHitchLength = 1.10,
            TankHitchLength = 2.60,
            TankRearHitch = 1.10,
            ImplementHitchLength = 3.20,
            ToolToPivot = 0.50,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 8.0
        }
    };

    private static List<Vec3> BuildTurnWithLegs(
        double radius, double lateral, bool turnRight, double entryLen, double exitLen, bool useSTurn)
    {
        var pts = new List<Vec3>();
        double step = 0.5;
        int nEntry = Math.Max(2, (int)Math.Round(entryLen / step));
        for (int i = 0; i < nEntry; i++)
        {
            double n = (entryLen * i) / nEntry;
            pts.Add(new Vec3(0.0, n, 0.0));
        }

        var arcStart = new Vec3(0.0, entryLen, 0.0);
        List<Vec3> arc = useSTurn
            ? SagittaTurnGeometry.BuildFenceSafeSTurn(arcStart, 0.0, turnRight, radius, lateral)
            : SagittaTurnGeometry.BuildOffsetArc(arcStart, 0.0, turnRight, radius, Math.Max(0.0, 2.0 * radius - lateral), Math.PI);

        pts.AddRange(arc);
        var end = arc[^1];
        int nExit = Math.Max(2, (int)Math.Round(exitLen / step));
        for (int i = 1; i <= nExit; i++)
        {
            double d = (exitLen * i) / nExit;
            pts.Add(new Vec3(end.Easting, end.Northing - d, Math.PI));
        }
        return pts;
    }
}
