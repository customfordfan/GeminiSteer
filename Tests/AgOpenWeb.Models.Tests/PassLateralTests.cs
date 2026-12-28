// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Models.Tests;

/// <summary>How far a point is beside a pass, + right of the way driven (<see cref="PassLateral"/>): the implement GPS
/// file's <c>impl_xte_cm</c>, which the field trials judge the implement by (phase 10).</summary>
[TestFixture]
public class PassLateralTests
{
    private static readonly List<Vec3> AbNorth = new() { new(0, 0, 0), new(0, 100, 0) };

    [Test]
    public void Right_of_an_AB_lines_pass_is_plus_the_way_it_is_driven()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PassLateral.RightOf(AbNorth, 0.3, 50, 0), Is.EqualTo(0.3).Within(1e-9), "driven north: east is right");
            Assert.That(PassLateral.RightOf(AbNorth, -0.3, 50, 0), Is.EqualTo(-0.3).Within(1e-9));
            Assert.That(PassLateral.RightOf(AbNorth, 0.3, 50, Math.PI), Is.EqualTo(-0.3).Within(1e-9), "driven south: east is left");
            Assert.That(PassLateral.RightOf(AbNorth, 0.3, 50, 0.3), Is.EqualTo(0.3).Within(1e-9), "a heading a little off the pass");
        });
    }

    [Test]
    public void An_AB_lines_pass_runs_on_past_its_two_points()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PassLateral.RightOf(AbNorth, 0.2, 900, 0), Is.EqualTo(0.2).Within(1e-9));
            Assert.That(PassLateral.RightOf(AbNorth, 0.2, -400, 0), Is.EqualTo(0.2).Within(1e-9));
        });
    }

    [Test]
    public void On_a_curve_the_nearest_stretch_counts_and_beside_a_bend_its_corner()
    {
        // north 50 m, then east 50 m: a right-angled bend to the right
        var curve = new List<Vec3> { new(0, 0, 0), new(0, 50, 0), new(50, 50, 0) };
        Assert.Multiple(() =>
        {
            Assert.That(PassLateral.RightOf(curve, -0.4, 20, 0), Is.EqualTo(-0.4).Within(1e-9), "on the first stretch");
            Assert.That(PassLateral.RightOf(curve, 20, 50.5, Math.PI / 2), Is.EqualTo(-0.5).Within(1e-9), "on the second, driven east: north is left");
            // outside the bend, 0.3 m north-west of the corner both ways
            double d = 0.3 / Math.Sqrt(2);
            Assert.That(PassLateral.RightOf(curve, -d, 50 + d, Math.PI / 4), Is.EqualTo(-0.3).Within(1e-9), "the corner itself, on the left");
        });
    }

    [Test]
    public void No_pass_or_no_number_is_not_a_number()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PassLateral.RightOf(null, 0, 0, 0), Is.NaN);
            Assert.That(PassLateral.RightOf(new List<Vec3> { new(0, 0, 0) }, 0, 0, 0), Is.NaN);
            Assert.That(PassLateral.RightOf(new List<Vec3> { new(1, 1, 0), new(1, 1, 0) }, 0, 0, 0), Is.NaN, "a pass with no length");
            Assert.That(PassLateral.RightOf(AbNorth, double.NaN, 0, 0), Is.NaN);
            Assert.That(PassLateral.RightOf(AbNorth, 0, 0, double.NaN), Is.NaN);
        });
    }
}
