// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class TerrainSurfaceTests
{
    private const double Tolerance = 1e-4;

    [Test]
    public void FlatTerrainSurface_ReturnsZeroElevationAndSlope()
    {
        var flat = FlatTerrainSurface.Instance;

        Assert.That(flat.GetElevation(123.4, 567.8), Is.EqualTo(0.0));

        var slope = flat.GetSlopeAt(123.4, 567.8, headingRad: 1.23);
        Assert.That(slope.ElevationM, Is.EqualTo(0.0));
        Assert.That(slope.CrossSlopeRad, Is.EqualTo(0.0));
        Assert.That(slope.GradeRad, Is.EqualTo(0.0));
    }

    [Test]
    public void UniformSlopeSurface_ElevationAndSlopeMatchHeading()
    {
        // 8 degree slope falling towards East (90 deg)
        var slopeSurf = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);

        double tan8 = Math.Tan(8.0 * (Math.PI / 180.0));
        double expectedElevAt100E = -100.0 * tan8;

        Assert.That(slopeSurf.GetElevation(100.0, 0.0), Is.EqualTo(expectedElevAt100E).Within(Tolerance));
        Assert.That(slopeSurf.GetElevation(0.0, 100.0), Is.EqualTo(0.0).Within(Tolerance));

        // Facing North (0 deg): ground drops to right (CrossSlope +8 deg, Grade 0)
        var northSlope = slopeSurf.GetSlopeAt(50.0, 50.0, headingRad: 0.0);
        Assert.That(northSlope.CrossSlopeDeg, Is.EqualTo(8.0).Within(0.01));
        Assert.That(northSlope.GradeDeg, Is.EqualTo(0.0).Within(0.01));

        // Facing East (90 deg): ground drops straight ahead (CrossSlope 0 deg, Grade -8 deg)
        var eastSlope = slopeSurf.GetSlopeAt(50.0, 50.0, headingRad: Math.PI / 2.0);
        Assert.That(eastSlope.CrossSlopeDeg, Is.EqualTo(0.0).Within(0.01));
        Assert.That(eastSlope.GradeDeg, Is.EqualTo(-8.0).Within(0.01));

        // Facing South (180 deg): ground drops to left (CrossSlope -8 deg, Grade 0)
        var southSlope = slopeSurf.GetSlopeAt(50.0, 50.0, headingRad: Math.PI);
        Assert.That(southSlope.CrossSlopeDeg, Is.EqualTo(-8.0).Within(0.01));
        Assert.That(southSlope.GradeDeg, Is.EqualTo(0.0).Within(0.01));

        // Facing West (270 deg): climbing uphill straight ahead (CrossSlope 0, Grade +8 deg)
        var westSlope = slopeSurf.GetSlopeAt(50.0, 50.0, headingRad: 3.0 * Math.PI / 2.0);
        Assert.That(westSlope.CrossSlopeDeg, Is.EqualTo(0.0).Within(0.01));
        Assert.That(westSlope.GradeDeg, Is.EqualTo(8.0).Within(0.01));
    }

    [Test]
    public void SouthwestIowaTerraceField_RidgeAndChannelElevations()
    {
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = 0.04,
            TerraceCurveRadiusM = 40.0,
            TerraceCenterE = 40.0,
            TerraceCenterN = 0.0,
            RidgeHeightM = 0.75,
            TerraceSpacingM = 44.0
        };

        // At center (40, 0), distance = 0
        // At dist = 40m along North axis: E = 40, N = 40.
        // de = 0, dn = 40 => dist = 40 => dist - R = 0 => sin(0) = 0.
        // Berm phase is 0.
        double zAtBermBase = terrain.GetElevation(40.0, 40.0);
        double tanSide = Math.Tan(8.0 * (Math.PI / 180.0));
        double expectedRegional = -40.0 * tanSide - 40.0 * 0.04;
        Assert.That(zAtBermBase, Is.EqualTo(expectedRegional).Within(Tolerance));

        // At dist = 40 + 44/4 = 51m (quarter wavelength):
        // sin(pi/2) = +1 => ridge crest adds +0.75m
        double zAtRidgeCrest = terrain.GetElevation(40.0, 51.0);
        double expectedRegionalCrest = -40.0 * tanSide - 51.0 * 0.04;
        Assert.That(zAtRidgeCrest, Is.EqualTo(expectedRegionalCrest + 0.75).Within(Tolerance));

        // At dist = 40 - 44/4 = 29m (three-quarter wavelength / negative phase):
        // sin(-pi/2) = -1 => channel trough subtracts -0.75m
        double zAtChannel = terrain.GetElevation(40.0, 29.0);
        double expectedRegionalChannel = -40.0 * tanSide - 29.0 * 0.04;
        Assert.That(zAtChannel, Is.EqualTo(expectedRegionalChannel - 0.75).Within(Tolerance));
    }

    [Test]
    public void SouthwestIowaTerraceField_AnalyticalGradientMatchesFiniteDifference()
    {
        var terrain = new SouthwestIowaTerraceField();

        double testE = 65.0;
        double testN = 30.0;
        double heading = 0.785398; // 45 deg

        var slope = terrain.GetSlopeAt(testE, testN, heading);

        // Compute finite difference approximation
        const double eps = 1e-4;
        double z0 = terrain.GetElevation(testE, testN);
        double numDz_dE = (terrain.GetElevation(testE + eps, testN) - terrain.GetElevation(testE - eps, testN)) / (2.0 * eps);
        double numDz_dN = (terrain.GetElevation(testE, testN + eps) - terrain.GetElevation(testE, testN - eps)) / (2.0 * eps);

        var numSlope = GroundSlope.FromGradient(z0, numDz_dE, numDz_dN, heading);

        Assert.That(slope.CrossSlopeRad, Is.EqualTo(numSlope.CrossSlopeRad).Within(1e-4));
        Assert.That(slope.GradeRad, Is.EqualTo(numSlope.GradeRad).Within(1e-4));
    }

    [Test]
    public void SouthwestIowaTerraceField_RidgeCrossingReversesSlope()
    {
        var terrain = new SouthwestIowaTerraceField
        {
            TerraceCenterE = 0.0,
            TerraceCenterN = 0.0,
            TerraceCurveRadiusM = 40.0,
            TerraceSpacingM = 40.0,
            RidgeHeightM = 1.0
        };

        // Heading radial North (heading = 0)
        // Just before crest (N = 48m, climbing towards crest at N = 50m)
        var slopeBeforeCrest = terrain.GetSlopeAt(0.0, 48.0, headingRad: 0.0);

        // Just after crest (N = 52m, descending away from crest)
        var slopeAfterCrest = terrain.GetSlopeAt(0.0, 52.0, headingRad: 0.0);

        // Before crest, longitudinal grade is climbing (positive)
        // After crest, longitudinal grade is descending (negative)
        Assert.That(slopeBeforeCrest.GradeRad, Is.GreaterThan(slopeAfterCrest.GradeRad));
    }
}
