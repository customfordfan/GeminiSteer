// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Models.Tests;

/// <summary>The slip of a trailed implement for each degree the tractor leans, learned from the slips measured (fork
/// only; <see cref="ImplementSlipByRoll"/>).</summary>
[TestFixture]
public class ImplementSlipByRollTests
{
    // metres driven back and forth across a slope that leans the tractor from -deg to +deg, a metre at a time
    private static void Work(ImplementSlipByRoll s, int metres, double deg, Func<double, double> slip)
    {
        for (int i = 0; i < metres; i++)
        {
            double roll = deg * Math.Sin(i * 0.1);
            s.Add(1, roll, slip(roll));
        }
    }

    [Test]
    public void It_says_nothing_before_fifty_metres_are_measured()
    {
        var s = new ImplementSlipByRoll();
        for (int i = 0; i < 50; i++) s.Add(1, 3, -0.05);   // the first ones have faded a little: not quite 50
        Assert.That(s.At(3), Is.NaN);
        s.Add(1, 3, -0.05);
        Assert.That(s.At(3), Is.EqualTo(-0.05).Within(1e-9));
    }

    [Test]
    public void A_slope_worked_for_a_while_gives_the_slip_a_degree()
    {
        var s = new ImplementSlipByRoll();
        Work(s, 1500, 5, r => -0.03 + 0.009 * r);
        Assert.Multiple(() =>
        {
            Assert.That(s.PerDegM, Is.EqualTo(0.009).Within(0.0008));
            Assert.That(s.At(5), Is.EqualTo(0.015).Within(0.005));
            Assert.That(s.At(-5), Is.EqualTo(-0.075).Within(0.005));
            Assert.That(s.At(0), Is.EqualTo(-0.03).Within(0.002));
        });
    }

    [Test]
    public void On_the_flat_the_noise_of_the_roll_makes_no_slope()
    {
        var s = new ImplementSlipByRoll();
        // the roll hardly moves, and what little it does goes with a slip of 3 cm more: 10 cm a degree if believed
        Work(s, 300, 0.3, r => -0.03 + 0.10 * r);
        Assert.That(s.PerDegM, Is.LessThan(0.002));
        Assert.That(s.At(6), Is.EqualTo(-0.03).Within(0.012), "a slope met then is told little more than the mean");
    }

    [Test]
    public void It_never_says_the_implement_slides_uphill_nor_more_than_two_centimetres_a_degree()
    {
        var uphill = new ImplementSlipByRoll();
        Work(uphill, 1500, 5, r => -0.01 * r);
        Assert.That(uphill.PerDegM, Is.EqualTo(0));

        var steep = new ImplementSlipByRoll();
        Work(steep, 1500, 5, r => 0.05 * r);
        Assert.That(steep.PerDegM, Is.EqualTo(ImplementSlipByRoll.MaxPerDegM));
    }

    [Test]
    public void Other_ground_takes_over_from_the_old()
    {
        var s = new ImplementSlipByRoll();
        Work(s, 4000, 5, r => 0.015 * r);
        Work(s, 6000, 5, r => -0.02 + 0.005 * r);   // three times FarM later
        Assert.That(s.PerDegM, Is.EqualTo(0.005).Within(0.001));
        Assert.That(s.At(0), Is.EqualTo(-0.02).Within(0.002));
    }

    [Test]
    public void Standing_still_and_numbers_that_are_not_numbers_teach_nothing()
    {
        var s = new ImplementSlipByRoll();
        Work(s, 100, 3, r => 0.01 * r);
        double m = s.MeasuredM, at = s.At(2);
        s.Add(0, 2, 0.5);
        s.Add(-1, 2, 0.5);
        s.Add(double.NaN, 2, 0.5);
        s.Add(double.PositiveInfinity, 2, 0.5);
        s.Add(1, double.NaN, 0.5);
        s.Add(1, 2, double.NaN);
        Assert.That(s.MeasuredM, Is.EqualTo(m));
        Assert.That(s.At(2), Is.EqualTo(at));
        Assert.That(s.At(double.NaN), Is.NaN);
    }

    [Test]
    public void Forgotten_it_says_nothing()
    {
        var s = new ImplementSlipByRoll();
        Work(s, 100, 3, r => 0.01 * r);
        s.Forget();
        Assert.That(s.Known, Is.False);
        Assert.That(s.At(2), Is.NaN);
        Assert.That(s.PerDegM, Is.EqualTo(0));
    }
}
