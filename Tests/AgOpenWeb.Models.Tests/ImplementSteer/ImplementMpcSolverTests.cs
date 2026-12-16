// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class ImplementMpcSolverTests
{
    [Test]
    public void SmallDenseQpSolver_BoxConstrained7x7_MatchesAnalyticalKktOptimum()
    {
        const int m = 7;
        Span<double> H = stackalloc double[m * m];
        Span<double> g = stackalloc double[m];
        Span<double> lo = stackalloc double[m];
        Span<double> hi = stackalloc double[m];
        Span<double> x = stackalloc double[m];

        // Tridiagonal SPD matrix with known unconstrained optimum outside box on indices 0 and 6
        for (int i = 0; i < m; i++)
        {
            H[i * m + i] = 4.0;
            if (i + 1 < m)
            {
                H[i * m + (i + 1)] = -1.0;
                H[(i + 1) * m + i] = -1.0;
            }
            lo[i] = -0.25;
            hi[i] = 0.25;
        }

        g[0] = -2.0; // pushes x[0] strongly toward +hi[0] = +0.25
        g[3] = 0.20; // interior variable
        g[6] = 2.0;  // pushes x[6] strongly toward -lo[6] = -0.25

        SmallDenseQpSolver.SolveBoxConstrained(m, H, g, lo, hi, x);

        Assert.That(x[0], Is.EqualTo(0.25).Within(1e-8));
        Assert.That(x[6], Is.EqualTo(-0.25).Within(1e-8));

        // Verify KKT optimality conditions across every variable
        for (int i = 0; i < m; i++)
        {
            double grad = g[i];
            for (int j = 0; j < m; j++) grad += H[i * m + j] * x[j];

            if (Math.Abs(x[i] - lo[i]) < 1e-7)
                Assert.That(grad, Is.GreaterThanOrEqualTo(-1e-6));
            else if (Math.Abs(x[i] - hi[i]) < 1e-7)
                Assert.That(grad, Is.LessThanOrEqualTo(1e-6));
            else
                Assert.That(grad, Is.EqualTo(0.0).Within(1e-6));
        }
    }

    [Test]
    public void UnconstrainedTractorCrab_SteepSideHill_FreelyStepsUphillToZeroWorkingPointError()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            Wheelbase = 2.88,
            TractorHitchLength = 1.10,
            ImplementHitchLength = 4.0,
            ToolToPivot = 0.50,
            MaxSteerAngleDeg = 40.0,
            SteerRateLimitDegS = 45.0,
            SteerLagSeconds = 0.10
        };

        var chain = new SlidingKinematicChain(config)
        {
            TractorSlipParams = SlipParameters.SandyGround,
            ImplementSlipParams = SlipParameters.SandyGround
        };
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            TractorSlipParams = SlipParameters.SandyGround,
            ImplementSlipParams = SlipParameters.SandyGround
        });
        var mpc = new ImplementLineMpcController(config, new ImplementMpcOptions
        {
            TractorSlipParams = SlipParameters.SandyGround,
            ImplementSlipParams = SlipParameters.SandyGround
        });
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);

        const double dt = 0.05;
        const double speedMs = 4.8;
        int totalSteps = (int)Math.Round(18.0 / dt);
        int settleSteps = (int)Math.Round(6.0 / dt);

        double cmdDeg = 0.0;
        double maxTractorAbs = 0.0;
        double lastWpAbs = double.MaxValue;

        for (int step = 0; step < totalSteps; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdDeg, speedMs, tSlope, iSlope);

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tf, imf, cmdDeg);
            var res = mpc.Solve(snap, path, dt, estimator.TrackMemory);
            cmdDeg = res.CommandedSteerAngleDeg;

            if (step >= settleSteps)
            {
                double absT = Math.Abs(path.Project(chain.State.TractorE, chain.State.TractorN).SignedCrossTrackM);
                if (absT > maxTractorAbs) maxTractorAbs = absT;
                lastWpAbs = Math.Abs(path.Project(chain.State.WorkingPointE, chain.State.WorkingPointN).SignedCrossTrackM);
            }
        }

        Assert.That(maxTractorAbs, Is.GreaterThan(0.35),
            $"Without an off-line limit, tractor should freely step uphill > 0.35 m (got {maxTractorAbs:F3} m)");
        Assert.That(lastWpAbs, Is.LessThan(0.05),
            $"Implement working point should hold tightly on the line (< 5 cm, got {lastWpAbs * 100:F2} cm)");
    }

    [Test]
    public void SafetyRule_LostImplementFixOrInvalidRoll_DisengagesImmediatelyAndNeverFallsBackToPurePursuit()
    {
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.35, 0.0, 0.0); // 35 cm off the AB line so Pure Pursuit would command a non-zero steer angle!

        var terrain = GroundSlopeSurfaceFlat.Instance;
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            TractorSlipParams = SlipParameters.SandyGround,
            ImplementSlipParams = SlipParameters.SandyGround
        });
        var mpc = new ImplementLineMpcController(config, new ImplementMpcOptions
        {
            TractorSlipParams = SlipParameters.SandyGround,
            ImplementSlipParams = SlipParameters.SandyGround
        });
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, 0.0);

        // 1. Healthy operation first
        for (int i = 0; i < 5; i++)
        {
            chain.Step(0.10, 0.0, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tf, imf, 0.0);
            var res = mpc.Solve(snap, path, 0.10, estimator.TrackMemory);
            Assert.That(res.IsValid, Is.True);
            Assert.That(res.ShouldDisengageAutoSteer, Is.False);
            Assert.That(Math.Abs(res.CommandedSteerAngleDeg), Is.GreaterThan(0.5));
        }

        // 2. Drop implement receiver for 0.50 s (> 0.30 s safety limit)
        sim.SimulatedImplementFixDropSec = 0.50;
        ImplementMpcSolveResult faultResult = default;
        for (int i = 0; i < 5; i++)
        {
            chain.Step(0.10, 0.0, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tf, imf, 0.0);
            faultResult = mpc.Solve(snap, path, 0.10, estimator.TrackMemory);
        }

        Assert.That(faultResult.IsValid, Is.False);
        Assert.That(faultResult.ShouldDisengageAutoSteer, Is.True);
        Assert.That(faultResult.CommandedSteerAngleDeg, Is.EqualTo(0.0),
            "Controller must output zero safe command and NEVER silently steer with Pure Pursuit when implement fix is lost");
        Assert.That(faultResult.SafetyReason, Does.Contain("Implement GPS fix lost"));
    }

    private sealed class GroundSlopeSurfaceFlat : ITerrainSurface
    {
        public static readonly GroundSlopeSurfaceFlat Instance = new();
        public double GetElevation(double easting, double northing) => 0.0;
        public GroundSlope GetSlopeAt(double easting, double northing, double headingRad) => GroundSlope.Flat;
    }
}
