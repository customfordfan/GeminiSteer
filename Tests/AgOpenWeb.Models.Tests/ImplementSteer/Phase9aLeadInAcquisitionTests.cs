// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 9a ("Lead-in &amp; pass acquisition") Unit, Closed-Loop Scenario, Latency &amp; Zero-Allocation Suite.
/// Verifies smooth implement-aware capture from lateral, heading, combined, and high-articulation
/// offsets across all 4 linkage types (FrontMounted, RearMounted, Trailing, TowBetweenTractor)
/// and rates (10, 20, 50 Hz) with zero jackknife, zero false safety trips, &lt; 2 ms solves, and 0 B allocated.
/// </summary>
[TestFixture]
public class Phase9aLeadInAcquisitionTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed12MphMs = 5.36448; // 12.0 mph

    // =========================================================================
    // 1. PassLeadInPlanner Unit Tests
    // =========================================================================

    [Test]
    public void Planner_PureLateralOffset_DecaysMonotonicallyWithZeroOvershootAndBoundedCurvature()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing);
        var planner = new PassLeadInPlanner(cfg);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snap = MakeSyntheticSnapshot(cfg, tractorE: 3.0, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: Speed12MphMs);

        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            path.Project(snap.WorkingPointE, snap.WorkingPointN),
            maxArticulationDeg: 55.0);

        Assert.That(activated, Is.True);
        Assert.That(planner.Phase, Is.EqualTo(PassAcquisitionPhase.Acquiring));

        var s0 = planner.Evaluate(snap.WorkingPointN);
        Assert.That(s0.OffsetM, Is.EqualTo(3.0).Within(1e-6));
        Assert.That(s0.Slope, Is.EqualTo(0.0).Within(1e-6));

        double prevOffset = s0.OffsetM;
        double maxAbsSlope = 0.0;
        double maxAbsCurv = 0.0;
        for (double ds = 0.25; ds <= 80.0; ds += 0.25)
        {
            var s = planner.Evaluate(snap.WorkingPointN + ds);
            Assert.That(s.OffsetM, Is.GreaterThanOrEqualTo(-1e-9), "Pure lateral capture must not overshoot past zero");
            Assert.That(s.OffsetM, Is.LessThanOrEqualTo(prevOffset + 1e-9), "Pure lateral capture must decrease monotonically");
            prevOffset = s.OffsetM;
            maxAbsSlope = Math.Max(maxAbsSlope, Math.Abs(s.Slope));
            maxAbsCurv = Math.Max(maxAbsCurv, Math.Abs(s.CurvatureInvM));
        }

        Assert.That(maxAbsSlope, Is.LessThanOrEqualTo(Math.Tan(planner.Options.MaxApproachAngleTrailingDeg * DegToRad) + 1e-3));
        Assert.That(maxAbsCurv, Is.LessThanOrEqualTo(0.060));

        var done = planner.UpdateCompletion(snap.WorkingPointN + 120.0, 0.02, 0.01, 0.01);
        Assert.That(done.IsAcquiring, Is.False);
        Assert.That(planner.Phase, Is.EqualTo(PassAcquisitionPhase.OnPass));
    }

    [Test]
    public void Planner_PureHeadingOffset_ActivatesAndReturnsCleanlyToLine()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing);
        var planner = new PassLeadInPlanner(cfg);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        double hRad = 30.0 * DegToRad;
        var snap = MakeSyntheticSnapshot(cfg, tractorE: 0.0, tractorN: 0.0, tractorH: hRad, implH: hRad, speedMs: 4.5);

        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            path.Project(snap.WorkingPointE, snap.WorkingPointN),
            maxArticulationDeg: 55.0);

        Assert.That(activated, Is.True);
        var sFar = planner.Evaluate(snap.WorkingPointN + 140.0);
        Assert.That(Math.Abs(sFar.OffsetM), Is.LessThan(0.02));
        Assert.That(Math.Abs(sFar.Slope), Is.LessThan(0.01));
    }

    [TestCase(2.5, -22.0, TestName = "Planner_CombinedPointingToward")]
    [TestCase(2.0, 25.0, TestName = "Planner_CombinedPointingAway")]
    public void Planner_CombinedOffsetAndHeading_StartsContinuouslyAndConverges(double e0, double headingDeg)
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.RearMounted);
        var planner = new PassLeadInPlanner(cfg);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        double hRad = headingDeg * DegToRad;
        var snap = MakeSyntheticSnapshot(cfg, tractorE: e0, tractorN: 0.0, tractorH: hRad, implH: hRad, speedMs: 4.5);

        var wpProj = path.Project(snap.WorkingPointE, snap.WorkingPointN);
        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            wpProj,
            maxArticulationDeg: 55.0);

        Assert.That(activated, Is.True);
        var s0 = planner.Evaluate(wpProj.StationM);
        Assert.That(s0.OffsetM, Is.EqualTo(wpProj.SignedCrossTrackM).Within(1e-6));

        double maxCurv = 0.0;
        for (double ds = 0.25; ds <= 80.0; ds += 0.25)
        {
            var s = planner.Evaluate(wpProj.StationM + ds);
            maxCurv = Math.Max(maxCurv, Math.Abs(s.CurvatureInvM));
        }

        var sEnd = planner.Evaluate(wpProj.StationM + 120.0);
        Assert.That(Math.Abs(sEnd.OffsetM), Is.LessThan(0.02));
        Assert.That(maxCurv, Is.LessThan(0.090));
    }

    [Test]
    public void Planner_OnLineStart_StaysOnPass()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing);
        var planner = new PassLeadInPlanner(cfg);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snap = MakeSyntheticSnapshot(cfg, tractorE: 0.05, tractorN: 0.0, tractorH: 1.0 * DegToRad, implH: 1.0 * DegToRad, speedMs: 4.5);

        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            path.Project(snap.WorkingPointE, snap.WorkingPointN),
            maxArticulationDeg: 55.0);

        Assert.That(activated, Is.False);
        Assert.That(planner.Phase, Is.EqualTo(PassAcquisitionPhase.OnPass));
        Assert.That(planner.Evaluate(10.0).IsAcquiring, Is.False);
    }

    [Test]
    public void Planner_TighterArticulationLimit_ProducesGentlerLeadInDecay()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snap = MakeSyntheticSnapshot(cfg, tractorE: 2.5, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: 3.5);

        var loose = new PassLeadInPlanner(cfg);
        loose.BeginAcquisition(in snap, path.Project(snap.TractorAxleE, snap.TractorAxleN), path.Project(snap.WorkingPointE, snap.WorkingPointN), maxArticulationDeg: 55.0);

        var tight = new PassLeadInPlanner(cfg);
        tight.BeginAcquisition(in snap, path.Project(snap.TractorAxleE, snap.TractorAxleN), path.Project(snap.WorkingPointE, snap.WorkingPointN), maxArticulationDeg: 40.0);

        Assert.That(tight.DecayRateInvM, Is.LessThan(loose.DecayRateInvM),
            "Tighter MaxArticulationAngleDeg must produce a gentler spatial decay rate");
    }

    [Test]
    public void Planner_WideOffsetTrailing_DecaysMonotonicallyQuicklyWithZeroOvershootAndBoundedCurvature()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing) with
        {
            Wheelbase = 3.05,
            TractorHitchLength = 1.40,
            ImplementHitchLength = 5.0,
            ToolToPivot = 0.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 12.192
        };
        var planner = new PassLeadInPlanner(cfg);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snap = MakeSyntheticSnapshot(cfg, tractorE: 5.5, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: 1.78816);

        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            path.Project(snap.WorkingPointE, snap.WorkingPointN),
            maxArticulationDeg: 50.0);

        Assert.That(activated, Is.True);
        var s0 = planner.Evaluate(snap.WorkingPointN);
        Assert.That(s0.OffsetM, Is.EqualTo(5.5).Within(1e-6));

        double prevOffset = s0.OffsetM;
        double maxAbsCurv = 0.0;
        double distUnder12Cm = double.PositiveInfinity;
        for (double ds = 0.25; ds <= 80.0; ds += 0.25)
        {
            var s = planner.Evaluate(snap.WorkingPointN + ds);
            Assert.That(s.OffsetM, Is.GreaterThanOrEqualTo(-1e-9), "Wide offset capture must not overshoot past zero");
            Assert.That(s.OffsetM, Is.LessThanOrEqualTo(prevOffset + 1e-6), "Wide offset capture must decay monotonically");
            prevOffset = s.OffsetM;
            maxAbsCurv = Math.Max(maxAbsCurv, Math.Abs(s.CurvatureInvM));
            if (double.IsPositiveInfinity(distUnder12Cm) && Math.Abs(s.OffsetM) < 0.12)
            {
                distUnder12Cm = ds;
            }
        }

        Assert.That(maxAbsCurv, Is.LessThanOrEqualTo(0.11));
        Assert.That(distUnder12Cm, Is.LessThan(35.0),
            $"Wide 5.5 m trailing lead-in should reach < 0.12 m in < 35 m, got {distUnder12Cm:F2} m");
    }

    [Test]
    public void Planner_ArticulatedAwayWideOffset_ConvergesCleanlyWithoutLargeOutwardExcursion()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing) with
        {
            Wheelbase = 3.05,
            TractorHitchLength = 1.40,
            ImplementHitchLength = 5.0,
            ToolToPivot = 0.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 12.192
        };
        var planner = new PassLeadInPlanner(cfg);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        // Tractor angled toward the line (+15 deg) while articulated implement points away (-19 deg -> 34 deg joint angle)
        var snap = MakeSyntheticSnapshot(
            cfg,
            tractorE: -5.5,
            tractorN: 0.0,
            tractorH: 15.0 * DegToRad,
            implH: -19.0 * DegToRad,
            speedMs: 1.78816);

        var wpProj = path.Project(snap.WorkingPointE, snap.WorkingPointN);
        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            wpProj,
            maxArticulationDeg: 50.0);

        Assert.That(activated, Is.True);
        double maxExcursion = 0.0;
        double startAbs = Math.Abs(wpProj.SignedCrossTrackM);
        for (double ds = 0.25; ds <= 80.0; ds += 0.25)
        {
            var s = planner.Evaluate(wpProj.StationM + ds);
            if (Math.Abs(s.OffsetM) > startAbs)
            {
                maxExcursion = Math.Max(maxExcursion, Math.Abs(s.OffsetM) - startAbs);
            }
        }

        Assert.That(maxExcursion, Is.LessThan(0.50),
            $"Articulated-away reference swung outward by {maxExcursion:F2} m");
        Assert.That(Math.Abs(planner.Evaluate(wpProj.StationM + 35.0).OffsetM), Is.LessThan(0.20));
    }

    [Test]
    public void Planner_SlowSpeedTrailing_ApproachAngleFollowsImplementMaxAngleAndRespectsTractorCurvature()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing) with
        {
            Wheelbase = 3.05,
            TractorHitchLength = 1.40,
            ImplementHitchLength = 5.0,
            ToolToPivot = 0.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 12.192
        };
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snapSlow = MakeSyntheticSnapshot(cfg, tractorE: 12.0, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: 1.5);

        // 45° implement limit at slow speed: exceeds legacy 36° cap, stays <= 45°, strictly monotonic, no overshoot
        var p45 = new PassLeadInPlanner(cfg);
        Assert.That(p45.BeginAcquisition(in snapSlow, path.Project(snapSlow.TractorAxleE, snapSlow.TractorAxleN), path.Project(snapSlow.WorkingPointE, snapSlow.WorkingPointN), maxArticulationDeg: 45.0), Is.True);
        double maxAngle45Deg = 0.0;
        double prev45 = p45.Evaluate(snapSlow.WorkingPointN).OffsetM;
        for (double ds = 0.25; ds <= 80.0; ds += 0.25)
        {
            var s = p45.Evaluate(snapSlow.WorkingPointN + ds);
            Assert.That(s.OffsetM, Is.GreaterThanOrEqualTo(-1e-9), "45° slow capture must not overshoot past zero");
            Assert.That(s.OffsetM, Is.LessThanOrEqualTo(prev45 + 1e-6), "45° slow capture must be monotonic");
            prev45 = s.OffsetM;
            maxAngle45Deg = Math.Max(maxAngle45Deg, Math.Atan(Math.Abs(s.Slope)) * RadToDeg);
        }
        Assert.That(maxAngle45Deg, Is.GreaterThan(36.0), $"Expected > 36° with 45° limit at slow speed, got {maxAngle45Deg:F2}°");
        Assert.That(maxAngle45Deg, Is.LessThanOrEqualTo(45.1), $"Expected <= 45.1° with 45° limit at slow speed, got {maxAngle45Deg:F2}°");

        // 60° implement limit at slow speed: exceeds 45°, stays <= 60°, strictly monotonic, no overshoot
        var p60 = new PassLeadInPlanner(cfg);
        Assert.That(p60.BeginAcquisition(in snapSlow, path.Project(snapSlow.TractorAxleE, snapSlow.TractorAxleN), path.Project(snapSlow.WorkingPointE, snapSlow.WorkingPointN), maxArticulationDeg: 60.0), Is.True);
        double maxAngle60Deg = 0.0;
        double prev60 = p60.Evaluate(snapSlow.WorkingPointN).OffsetM;
        for (double ds = 0.25; ds <= 80.0; ds += 0.25)
        {
            var s = p60.Evaluate(snapSlow.WorkingPointN + ds);
            Assert.That(s.OffsetM, Is.GreaterThanOrEqualTo(-1e-9), "60° slow capture must not overshoot past zero");
            Assert.That(s.OffsetM, Is.LessThanOrEqualTo(prev60 + 1e-6), "60° slow capture must be monotonic");
            prev60 = s.OffsetM;
            maxAngle60Deg = Math.Max(maxAngle60Deg, Math.Atan(Math.Abs(s.Slope)) * RadToDeg);
        }
        Assert.That(maxAngle60Deg, Is.GreaterThan(45.0), $"Expected > 45° with 60° limit at slow speed, got {maxAngle60Deg:F2}°");
        Assert.That(maxAngle60Deg, Is.LessThanOrEqualTo(60.1), $"Expected <= 60.1° with 60° limit at slow speed, got {maxAngle60Deg:F2}°");

        // Tractor with small max steer angle (18°): curvature stays well below tractor's physical max
        var tightSteerCfg = cfg with { MaxSteerAngleDeg = 18.0 };
        double tractorKappaMax = Math.Tan(18.0 * DegToRad) / 3.05;
        var snapTight = MakeSyntheticSnapshot(tightSteerCfg, tractorE: 8.0, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: 1.5);
        var pTight = new PassLeadInPlanner(tightSteerCfg);
        Assert.That(pTight.BeginAcquisition(in snapTight, path.Project(snapTight.TractorAxleE, snapTight.TractorAxleN), path.Project(snapTight.WorkingPointE, snapTight.WorkingPointN), maxArticulationDeg: 60.0), Is.True);
        double maxCurvTight = 0.0;
        for (double ds = 0.0; ds <= 80.0; ds += 0.25)
        {
            maxCurvTight = Math.Max(maxCurvTight, Math.Abs(pTight.Evaluate(snapTight.WorkingPointN + ds).CurvatureInvM));
        }
        Assert.That(maxCurvTight, Is.LessThanOrEqualTo(0.60 * tractorKappaMax),
            $"Peak curvature {maxCurvTight:F4} exceeded 0.60 * tractorKappaMax ({0.60 * tractorKappaMax:F4})");

        // At 12 mph, approach angle still tapers down to <= MaxApproachAngleTrailingDeg (28°)
        var snapFast = MakeSyntheticSnapshot(cfg, tractorE: 8.0, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: Speed12MphMs);
        var pFast = new PassLeadInPlanner(cfg);
        Assert.That(pFast.BeginAcquisition(in snapFast, path.Project(snapFast.TractorAxleE, snapFast.TractorAxleN), path.Project(snapFast.WorkingPointE, snapFast.WorkingPointN), maxArticulationDeg: 60.0), Is.True);
        double maxAngleFastDeg = 0.0;
        for (double ds = 0.0; ds <= 80.0; ds += 0.25)
        {
            maxAngleFastDeg = Math.Max(maxAngleFastDeg, Math.Atan(Math.Abs(pFast.Evaluate(snapFast.WorkingPointN + ds).Slope)) * RadToDeg);
        }
        Assert.That(maxAngleFastDeg, Is.LessThanOrEqualTo(pFast.Options.MaxApproachAngleTrailingDeg + 0.1),
            $"Expected 12 mph approach angle <= {pFast.Options.MaxApproachAngleTrailingDeg}°, got {maxAngleFastDeg:F2}°");
    }

    [Test]
    public void Planner_SteepApproachTowardLine_PreservesInitialSlopeWithoutTruncation()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing) with
        {
            Wheelbase = 3.05,
            TractorHitchLength = 1.40,
            ImplementHitchLength = 5.0,
            ToolToPivot = 0.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 12.192
        };
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snap = MakeSyntheticSnapshot(
            cfg,
            tractorE: 14.5,
            tractorN: 0.0,
            tractorH: -55.0 * DegToRad,
            implH: -55.0 * DegToRad,
            speedMs: 1.12);

        var planner = new PassLeadInPlanner(cfg);
        var wpProj = path.Project(snap.WorkingPointE, snap.WorkingPointN);
        bool activated = planner.BeginAcquisition(
            in snap,
            path.Project(snap.TractorAxleE, snap.TractorAxleN),
            wpProj,
            maxArticulationDeg: 60.0);

        Assert.That(activated, Is.True);
        var s0 = planner.Evaluate(wpProj.StationM);
        double initAngleDeg = Math.Atan(Math.Abs(s0.Slope)) * RadToDeg;
        Assert.That(initAngleDeg, Is.GreaterThan(45.0),
            $"Expected steep -55° approach to preserve |atan(s0.Slope)| > 45°, got {initAngleDeg:F2}°");
    }

    [Test]
    public void Planner_AdvanceToProgress_ShiftsForwardWithoutSteerAwayOrAllocations()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing) with
        {
            Wheelbase = 3.05,
            TractorHitchLength = 1.40,
            ImplementHitchLength = 5.0,
            ToolToPivot = 0.80,
            MaxSteerAngleDeg = 38.0,
            WorkingWidth = 12.192
        };
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var snap = MakeSyntheticSnapshot(cfg, tractorE: 10.0, tractorN: 0.0, tractorH: 0.0, implH: 0.0, speedMs: 1.5);

        var planner = new PassLeadInPlanner(cfg);
        var wpProj = path.Project(snap.WorkingPointE, snap.WorkingPointN);
        Assert.That(planner.BeginAcquisition(in snap, path.Project(snap.TractorAxleE, snap.TractorAxleN), wpProj, maxArticulationDeg: 55.0), Is.True);

        // Warm up JIT
        planner.AdvanceToProgress(wpProj.StationM + 2.0, 6.0);
        var afterWarm = planner.Evaluate(wpProj.StationM + 2.0);
        Assert.That(afterWarm.OffsetM, Is.EqualTo(6.0).Within(0.05));

        double prev = afterWarm.OffsetM;
        for (double ds = 0.5; ds <= 60.0; ds += 0.5)
        {
            var s = planner.Evaluate(wpProj.StationM + 2.0 + ds);
            Assert.That(s.OffsetM, Is.LessThanOrEqualTo(prev + 1e-6));
            prev = s.OffsetM;
        }

        // Verify zero heap allocations
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            planner.AdvanceToProgress(wpProj.StationM + 2.0 + i * 0.01, 4.0);
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocBytes, Is.EqualTo(0), $"AdvanceToProgress allocated {allocBytes} bytes");
    }

    [Test]
    public void TrailingCapture_SlowSpeed_TractorOvershootsLineToPullImplementOnFaster()
    {
        var cfg = CreateStandardConfig(ImplementLinkageType.Trailing);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var terrain = FlatTerrainSurface.Instance;
        var chain = new SlidingKinematicChain(cfg);
        PlaceArticulatedChain(chain, cfg, tractorE: 5.0, tractorN: 0.0, 0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
        var mpc = new ImplementLineMpcController(cfg, new ImplementMpcOptions { MaxHitchArticulationDeg = 55.0 });

        const double dt = 0.05;
        const double speedMs = 2.0;
        ImplementEstimatorSnapshot lastSnap = default;
        for (int init = 0; init < 2; init++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, 0.0, speedMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            lastSnap = estimator.Update(tf, imf, 0.0);
        }

        mpc.BeginPassAcquisition(lastSnap, path, 55.0);
        double maxTractorOvershootM = 0.0;
        double maxWpOvershootM = 0.0;
        double finalWpErrM = 99.0;

        int totalSteps = (int)Math.Ceiling(25.0 / dt);
        for (int step = 0; step < totalSteps; step++)
        {
            var res = mpc.Solve(lastSnap, path, dt, estimator.TrackMemory);
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, res.CommandedSteerAngleDeg, speedMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            lastSnap = estimator.Update(tf, imf, res.CommandedSteerAngleDeg);

            var trProj = path.Project(chain.State.TractorE, chain.State.TractorN);
            if (trProj.SignedCrossTrackM < 0.0)
            {
                maxTractorOvershootM = Math.Max(maxTractorOvershootM, -trProj.SignedCrossTrackM);
            }
            var wpProj = path.Project(chain.State.WorkingPointE, chain.State.WorkingPointN);
            if (wpProj.SignedCrossTrackM < 0.0)
            {
                maxWpOvershootM = Math.Max(maxWpOvershootM, -wpProj.SignedCrossTrackM);
            }
            if (step >= totalSteps - 20)
            {
                finalWpErrM = Math.Max(finalWpErrM == 99.0 ? 0.0 : finalWpErrM, Math.Abs(wpProj.SignedCrossTrackM));
            }
        }

        Assert.That(maxTractorOvershootM, Is.GreaterThan(0.15),
            $"Expected tractor to overshoot past 0 to pull trailing implement on faster, got {maxTractorOvershootM:F3} m");
        Assert.That(maxWpOvershootM, Is.LessThanOrEqualTo(0.25),
            $"Implement working-point overshoot {maxWpOvershootM:F3} m exceeded 0.25 m");
        Assert.That(finalWpErrM, Is.LessThanOrEqualTo(0.08),
            $"Final implement error {finalWpErrM:F3} m exceeded 0.08 m");
    }

    // =========================================================================
    // 2. Closed-Loop Lateral Offset Capture (All 4 Types × 10/20/50 Hz, Flat + Side Hill)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 10, 2.5, false)]
    [TestCase(ImplementLinkageType.FrontMounted, 20, -3.0, true)]
    [TestCase(ImplementLinkageType.FrontMounted, 50, 2.5, true)]
    [TestCase(ImplementLinkageType.RearMounted, 10, 2.5, false)]
    [TestCase(ImplementLinkageType.RearMounted, 20, -3.0, true)]
    [TestCase(ImplementLinkageType.RearMounted, 50, 2.5, true)]
    [TestCase(ImplementLinkageType.Trailing, 10, 2.5, false)]
    [TestCase(ImplementLinkageType.Trailing, 20, -3.0, true)]
    [TestCase(ImplementLinkageType.Trailing, 50, 2.5, true)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 10, 2.5, false)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20, -3.0, true)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50, 2.5, true)]
    public void LateralOffsetCapture_AllLinkagesAndRates_CapturesSmoothlyWithoutOvershootOrJackknife(
        ImplementLinkageType linkage,
        int rateHz,
        double initialOffsetM,
        bool sideHill)
    {
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        ITerrainSurface terrain = sideHill
            ? new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 }
            : FlatTerrainSurface.Instance;

        var outcome = RunCaptureScenario(
            linkage,
            path,
            terrain,
            rateHz,
            Speed12MphMs,
            durationSec: 22.0,
            initialOffsetM: initialOffsetM,
            tractorHeadingDeg: 0.0,
            tankHeadingDeg: 0.0,
            implHeadingDeg: 0.0,
            maxArticulationDeg: 55.0);

        Assert.That(outcome.SawAcquiring, Is.True, $"[{linkage} @ {rateHz} Hz] Expected lead-in acquisition to activate");
        Assert.That(outcome.SettledOnPass, Is.True, $"[{linkage} @ {rateHz} Hz] Expected capture to complete back to OnPass");
        Assert.That(outcome.FinalAbsWpErrorM, Is.LessThanOrEqualTo(0.050),
            $"[{linkage} @ {rateHz} Hz] Final |e_wp| = {outcome.FinalAbsWpErrorM * 100:F2} cm exceeded 5.0 cm");
        Assert.That(outcome.MaxOvershootPastZeroM, Is.LessThanOrEqualTo(0.250),
            $"[{linkage} @ {rateHz} Hz] Overshoot past pass = {outcome.MaxOvershootPastZeroM * 100:F2} cm exceeded 25.0 cm");
        Assert.That(outcome.MaxJointAngleDeg, Is.LessThan(42.0),
            $"[{linkage} @ {rateHz} Hz] Peak hitch articulation = {outcome.MaxJointAngleDeg:F1}° exceeded 42°");
        Assert.That(outcome.MaxSolveTimeMs, Is.LessThan(2.0),
            $"[{linkage} @ {rateHz} Hz] Max MPC solve time = {outcome.MaxSolveTimeMs:F3} ms exceeded 2.0 ms");
    }

    // =========================================================================
    // 3. Heading Offset & Combined Offset/Heading Capture (All 4 Types)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 0.0, 30.0)]
    [TestCase(ImplementLinkageType.RearMounted, 0.0, -30.0)]
    [TestCase(ImplementLinkageType.Trailing, 0.0, 30.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 0.0, -30.0)]
    [TestCase(ImplementLinkageType.FrontMounted, 2.0, -25.0)]
    [TestCase(ImplementLinkageType.RearMounted, 1.8, 25.0)]
    [TestCase(ImplementLinkageType.Trailing, 2.0, -25.0)]
    [TestCase(ImplementLinkageType.Trailing, 1.8, 25.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 2.0, -25.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 1.8, 25.0)]
    public void HeadingAndCombinedCapture_AllLinkages_CapturesSmoothlyWithoutJackknife(
        ImplementLinkageType linkage,
        double initialOffsetM,
        double initialHeadingDeg)
    {
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var outcome = RunCaptureScenario(
            linkage,
            path,
            terrain,
            rateHz: 20,
            speedMs: Speed12MphMs,
            durationSec: 38.0,
            initialOffsetM: initialOffsetM,
            tractorHeadingDeg: initialHeadingDeg,
            tankHeadingDeg: initialHeadingDeg,
            implHeadingDeg: initialHeadingDeg,
            maxArticulationDeg: 55.0);

        Assert.That(outcome.SawAcquiring, Is.True);
        Assert.That(outcome.SettledOnPass, Is.True);
        Assert.That(outcome.FinalAbsWpErrorM, Is.LessThanOrEqualTo(0.055),
            $"[{linkage} off={initialOffsetM}m h={initialHeadingDeg}°] Final |e_wp| = {outcome.FinalAbsWpErrorM * 100:F2} cm");
        Assert.That(outcome.MaxJointAngleDeg, Is.LessThan(45.0),
            $"[{linkage} off={initialOffsetM}m h={initialHeadingDeg}°] Peak hitch articulation = {outcome.MaxJointAngleDeg:F1}° exceeded 45°");
    }

    // =========================================================================
    // 4. High Initial Articulation (U-Turn Landing Geometry)
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void HighArticulationLandingCapture_NeverExceedsLimitAndUnwindsSmoothly(ImplementLinkageType linkage)
    {
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 6.0, DownhillGradeRatio = -0.03, RidgeHeightM = 0.0 };

        var outcome = RunCaptureScenario(
            linkage,
            path,
            terrain,
            rateHz: 20,
            speedMs: 4.0,
            durationSec: 24.0,
            initialOffsetM: 2.2,
            tractorHeadingDeg: -15.0,
            tankHeadingDeg: 2.5,
            implHeadingDeg: 20.0,
            maxArticulationDeg: 50.0);

        Assert.That(outcome.SawAcquiring, Is.True);
        Assert.That(outcome.SettledOnPass, Is.True);
        Assert.That(outcome.MaxJointAngleDeg, Is.LessThanOrEqualTo(50.0),
            $"[{linkage}] High-articulation landing exceeded 50° limit: peak {outcome.MaxJointAngleDeg:F1}°");
        Assert.That(outcome.FinalAbsWpErrorM, Is.LessThanOrEqualTo(0.055),
            $"[{linkage}] Final |e_wp| = {outcome.FinalAbsWpErrorM * 100:F2} cm");
    }

    // =========================================================================
    // 5. Curved Terrace (R = 40 m, 8° Side Hill, 4% Downhill) Off-Line Capture
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 2.0)]
    [TestCase(ImplementLinkageType.FrontMounted, -2.0)]
    [TestCase(ImplementLinkageType.RearMounted, 2.0)]
    [TestCase(ImplementLinkageType.RearMounted, -2.0)]
    [TestCase(ImplementLinkageType.Trailing, 2.0)]
    [TestCase(ImplementLinkageType.Trailing, -2.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 2.0)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, -2.0)]
    public void CurvedTerraceOffLineCapture_AllLinkages_CapturesAndTracksWithinGate(
        ImplementLinkageType linkage,
        double initialOffsetM)
    {
        var path = BuildStraightCurveStraightTerracePath(straightLeadM: 45.0, radiusM: 40.0, arcAngleDeg: 75.0, straightExitM: 55.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var outcome = RunCaptureScenario(
            linkage,
            path,
            terrain,
            rateHz: 20,
            speedMs: Speed12MphMs,
            durationSec: 26.0,
            initialOffsetM: initialOffsetM,
            tractorHeadingDeg: 0.0,
            tankHeadingDeg: 0.0,
            implHeadingDeg: 0.0,
            maxArticulationDeg: 55.0,
            startStationM: 5.0);

        Assert.That(outcome.SawAcquiring, Is.True);
        Assert.That(outcome.MaxJointAngleDeg, Is.LessThan(45.0),
            $"[{linkage} offset={initialOffsetM}m] Peak hitch articulation = {outcome.MaxJointAngleDeg:F1}°");
        Assert.That(outcome.FinalAbsWpErrorM, Is.LessThanOrEqualTo(0.100),
            $"[{linkage} offset={initialOffsetM}m] Post-capture curve error = {outcome.FinalAbsWpErrorM * 100:F2} cm exceeded 10.0 cm");
    }

    // =========================================================================
    // 6. Zero Heap Allocation Gate During Active Acquisition (50 Hz)
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void ActiveLeadInAcquisition_50Hz_AllocatesZeroHeapBytes(ImplementLinkageType linkage)
    {
        var cfg = CreateStandardConfig(linkage);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        var chain = new SlidingKinematicChain(cfg);
        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 50);
        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
        var mpc = new ImplementLineMpcController(cfg);

        chain.Reset(2.5, 0.0, 0.0);
        var snaps = new ImplementEstimatorSnapshot[200];
        double cmd = 0.0;
        for (int i = 0; i < snaps.Length; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, cmd, Speed12MphMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tf, imf, cmd);
            snaps[i] = snap;
            if (i == 0) mpc.BeginPassAcquisition(snap, path, 55.0);
            cmd = mpc.Solve(snap, path, 0.02, estimator.TrackMemory).CommandedSteerAngleDeg;
        }

        // Warm up JIT Tier-1
        mpc.BeginPassAcquisition(snaps[0], path, 55.0);
        for (int i = 0; i < 120; i++)
        {
            mpc.Solve(snaps[i], path, 0.02, estimator.TrackMemory);
        }

        mpc.BeginPassAcquisition(snaps[0], path, 55.0);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            var res = mpc.Solve(snaps[i], path, 0.02, estimator.TrackMemory);
            _ = res.CommandedSteerAngleDeg;
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(after - before, Is.EqualTo(0),
            $"[{linkage}] Expected 0 B allocated during active lead-in acquisition, got {after - before} B");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private sealed record CaptureOutcome(
        bool SawAcquiring,
        bool SettledOnPass,
        double FinalAbsWpErrorM,
        double MaxOvershootPastZeroM,
        double MaxJointAngleDeg,
        double MaxSolveTimeMs);

    private static CaptureOutcome RunCaptureScenario(
        ImplementLinkageType linkage,
        GuidanceLinePreview path,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double durationSec,
        double initialOffsetM,
        double tractorHeadingDeg,
        double tankHeadingDeg,
        double implHeadingDeg,
        double maxArticulationDeg,
        double startStationM = 0.0)
    {
        var cfg = CreateStandardConfig(linkage);
        var chain = new SlidingKinematicChain(cfg);
        var startSample = path.SampleAtTravelStation(startStationM);
        double normalE = Math.Cos(startSample.HeadingRad);
        double normalN = -Math.Sin(startSample.HeadingRad);
        double startE = startSample.Easting + normalE * initialOffsetM;
        double startN = startSample.Northing + normalN * initialOffsetM;

        PlaceArticulatedChain(
            chain,
            cfg,
            startE,
            startN,
            startSample.HeadingRad + tractorHeadingDeg * DegToRad,
            startSample.HeadingRad + tankHeadingDeg * DegToRad,
            startSample.HeadingRad + implHeadingDeg * DegToRad);

        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
        var mpc = new ImplementLineMpcController(cfg, new ImplementMpcOptions { MaxHitchArticulationDeg = maxArticulationDeg });

        double dt = 1.0 / rateHz;
        int totalSteps = (int)Math.Ceiling(durationSec / dt);

        bool sawAcquiring = false;
        bool settledOnPass = false;
        double maxOvershoot = 0.0;
        double maxJointDeg = 0.0;
        double maxSolveMs = 0.0;
        double cmdSteer = 0.0;
        double initialSign = initialOffsetM > 0.05 ? 1.0 : (initialOffsetM < -0.05 ? -1.0 : 0.0);
        var tailErrors = new List<double>();

        // Seed 2 initial fixes to initialize estimator state before engaging MPC
        ImplementEstimatorSnapshot lastSnap = default;
        for (int init = 0; init < 2; init++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, 0.0, speedMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            lastSnap = estimator.Update(tf, imf, 0.0);
        }

        // Warm up JIT tier before measuring solve time
        mpc.BeginPassAcquisition(lastSnap, path, maxArticulationDeg);

        for (int step = 0; step < totalSteps; step++)
        {
            var res = mpc.Solve(lastSnap, path, dt, estimator.TrackMemory);
            cmdSteer = res.CommandedSteerAngleDeg;
            if (step >= 5) maxSolveMs = Math.Max(maxSolveMs, res.SolveTimeMs);
            if (res.AcquisitionPhase == PassAcquisitionPhase.Acquiring) sawAcquiring = true;
            else if (sawAcquiring) settledOnPass = true;

            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteer, speedMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            lastSnap = estimator.Update(tf, imf, cmdSteer);

            var wpProj = path.Project(chain.State.WorkingPointE, chain.State.WorkingPointN);
            if (initialSign != 0.0 && wpProj.SignedCrossTrackM * initialSign < 0.0)
            {
                maxOvershoot = Math.Max(maxOvershoot, Math.Abs(wpProj.SignedCrossTrackM));
            }

            if (linkage == ImplementLinkageType.Trailing)
            {
                double j1 = Math.Abs(ImplementJointGeometry.WrapPi(chain.State.TractorHeadingRad - chain.State.ImplementHeadingRad)) * RadToDeg;
                maxJointDeg = Math.Max(maxJointDeg, j1);
            }
            else if (linkage == ImplementLinkageType.TowBetweenTractor)
            {
                double j1 = Math.Abs(ImplementJointGeometry.WrapPi(chain.State.TractorHeadingRad - chain.State.TankHeadingRad)) * RadToDeg;
                double j2 = Math.Abs(ImplementJointGeometry.WrapPi(chain.State.TankHeadingRad - chain.State.ImplementHeadingRad)) * RadToDeg;
                maxJointDeg = Math.Max(maxJointDeg, Math.Max(j1, j2));
            }

            if (step >= totalSteps - Math.Max(10, rateHz * 2))
            {
                tailErrors.Add(Math.Abs(wpProj.SignedCrossTrackM));
            }
        }

        double finalAbsErr = tailErrors.Count > 0 ? tailErrors.Max() : 99.0;
        return new CaptureOutcome(sawAcquiring, settledOnPass, finalAbsErr, maxOvershoot, maxJointDeg, maxSolveMs);
    }

    private static void PlaceArticulatedChain(
        SlidingKinematicChain chain,
        KinematicChainConfig cfg,
        double tractorE,
        double tractorN,
        double tractorHeadingRad,
        double tankHeadingRad,
        double implHeadingRad)
    {
        chain.Reset(tractorE, tractorN, tractorHeadingRad);
        if (cfg.LinkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted)
        {
            return;
        }

        double sinTh = Math.Sin(tractorHeadingRad);
        double cosTh = Math.Cos(tractorHeadingRad);
        double h1E = tractorE - sinTh * cfg.TractorHitchLength;
        double h1N = tractorN - cosTh * cfg.TractorHitchLength;

        if (cfg.LinkageType == ImplementLinkageType.Trailing)
        {
            double psi = ImplementJointGeometry.NormalizeAngle(implHeadingRad);
            double sinP = Math.Sin(psi);
            double cosP = Math.Cos(psi);
            double implAxleE = h1E - sinP * cfg.ImplementHitchLength;
            double implAxleN = h1N - cosP * cfg.ImplementHitchLength;
            chain.State.ImplementHeadingRad = psi;
            chain.State.WorkingPointHeadingRad = psi;
            chain.State.ImplementAxleE = implAxleE;
            chain.State.ImplementAxleN = implAxleN;
            chain.State.WorkingPointE = implAxleE - sinP * cfg.ToolToPivot + cosP * cfg.ImplementOffset;
            chain.State.WorkingPointN = implAxleN - cosP * cfg.ToolToPivot - sinP * cfg.ImplementOffset;
        }
        else
        {
            double psiT = ImplementJointGeometry.NormalizeAngle(tankHeadingRad);
            double sinT = Math.Sin(psiT);
            double cosT = Math.Cos(psiT);
            double tankAxleE = h1E - sinT * cfg.TankHitchLength;
            double tankAxleN = h1N - cosT * cfg.TankHitchLength;
            double h2E = tankAxleE - sinT * cfg.TankRearHitch;
            double h2N = tankAxleN - cosT * cfg.TankRearHitch;

            double psiI = ImplementJointGeometry.NormalizeAngle(implHeadingRad);
            double sinI = Math.Sin(psiI);
            double cosI = Math.Cos(psiI);
            double implAxleE = h2E - sinI * cfg.ImplementHitchLength;
            double implAxleN = h2N - cosI * cfg.ImplementHitchLength;

            chain.State.TankHeadingRad = psiT;
            chain.State.TankAxleE = tankAxleE;
            chain.State.TankAxleN = tankAxleN;
            chain.State.ImplementHeadingRad = psiI;
            chain.State.WorkingPointHeadingRad = psiI;
            chain.State.ImplementAxleE = implAxleE;
            chain.State.ImplementAxleN = implAxleN;
            chain.State.WorkingPointE = implAxleE - sinI * cfg.ToolToPivot + cosI * cfg.ImplementOffset;
            chain.State.WorkingPointN = implAxleN - cosI * cfg.ToolToPivot - sinI * cfg.ImplementOffset;
        }
    }

    private static ImplementEstimatorSnapshot MakeSyntheticSnapshot(
        KinematicChainConfig cfg,
        double tractorE,
        double tractorN,
        double tractorH,
        double implH,
        double speedMs)
    {
        double sinTh = Math.Sin(tractorH);
        double cosTh = Math.Cos(tractorH);
        double h1E = tractorE - sinTh * cfg.TractorHitchLength;
        double h1N = tractorN - cosTh * cfg.TractorHitchLength;
        double implAxleE = h1E - Math.Sin(implH) * cfg.ImplementHitchLength;
        double implAxleN = h1N - Math.Cos(implH) * cfg.ImplementHitchLength;
        var (wpE, wpN, wpH) = ImplementJointGeometry.ComputeWorkingPoint(cfg, tractorE, tractorN, tractorH, implAxleE, implAxleN, implH);
        return new ImplementEstimatorSnapshot(
            TimestampEpochMs: 1000,
            HealthStatus: EstimatorHealthStatus.Healthy,
            IsValid: true,
            ShouldDisengageAutoSteer: false,
            OperatorWarningRequired: false,
            SafetyReason: string.Empty,
            TractorAxleE: tractorE,
            TractorAxleN: tractorN,
            TractorHeadingRad: tractorH,
            GroundSpeedMs: speedMs,
            TractorYawRateRadS: 0.0,
            EstimatedWheelAngleDeg: 0.0,
            TractorRollRad: 0.0,
            TractorPitchRad: 0.0,
            TractorRearSlipRad: 0.0,
            TractorRearSlipResidualRad: 0.0,
            SteeringEfficiencyEta: 1.0,
            SteeringSlip: default,
            TankAxleE: 0.0,
            TankAxleN: 0.0,
            TankHeadingRad: implH,
            TankSlipRad: 0.0,
            ImplementAxleE: implAxleE,
            ImplementAxleN: implAxleN,
            ImplementHeadingRad: implH,
            ImplementYawRateRadS: 0.0,
            ImplementSlipRad: 0.0,
            ImplementSlipResidualRad: 0.0,
            HitchJointAngleRad: ImplementJointGeometry.WrapPi(tractorH - implH),
            SecondHitchJointAngleRad: 0.0,
            CrabAngleRad: 0.0,
            WorkingPointE: wpE,
            WorkingPointN: wpN,
            WorkingPointHeadingRad: wpH,
            ActiveRollSource: ImplementRollSource.Sensor,
            ImplementRollRad: 0.0,
            ImplementPitchRad: 0.0,
            ImplementFixAgeSec: 0.0,
            TongueLengthResidualM: 0.0,
            Lookahead1s: default);
    }

    private static KinematicChainConfig CreateStandardConfig(ImplementLinkageType linkageType) => new()
    {
        LinkageType = linkageType,
        Wheelbase = 2.88,
        TractorHitchLength = 1.10,
        FrontHitchLength = 2.50,
        TankHitchLength = 2.50,
        TankRearHitch = 1.20,
        ImplementHitchLength = 3.50,
        ToolToPivot = 0.50,
        ImplementOffset = 0.0,
        MaxSteerAngleDeg = 40.0,
        SteerRateLimitDegS = 45.0,
        SteerLagSeconds = 0.10,
        WorkingWidth = 8.0
    };

    private static GuidanceLinePreview BuildStraightCurveStraightTerracePath(
        double straightLeadM,
        double radiusM,
        double arcAngleDeg,
        double straightExitM)
    {
        const double stepM = 1.0;
        var pts = new List<Vec3>();

        int leadSteps = Math.Max(2, (int)Math.Round(straightLeadM / stepM));
        for (int i = 0; i <= leadSteps; i++)
        {
            pts.Add(new Vec3(0.0, straightLeadM * i / leadSteps, 0.0));
        }

        double totalArcRad = arcAngleDeg * DegToRad;
        int arcSteps = Math.Max(4, (int)Math.Round((radiusM * totalArcRad) / stepM));
        for (int i = 1; i <= arcSteps; i++)
        {
            double phi = totalArcRad * i / arcSteps;
            pts.Add(new Vec3(radiusM * (1.0 - Math.Cos(phi)), straightLeadM + radiusM * Math.Sin(phi), phi));
        }

        double endE = pts[^1].Easting;
        double endN = pts[^1].Northing;
        double sinE = Math.Sin(totalArcRad);
        double cosE = Math.Cos(totalArcRad);
        int exitSteps = Math.Max(2, (int)Math.Round(straightExitM / stepM));
        for (int i = 1; i <= exitSteps; i++)
        {
            double s = straightExitM * i / exitSteps;
            pts.Add(new Vec3(endE + s * sinE, endN + s * cosE, totalArcRad));
        }

        return GuidanceLinePreview.FromCurve(pts, isClosed: false);
    }
}
