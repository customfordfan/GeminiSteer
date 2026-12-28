// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>The ground under a tractor's antenna, taken back down its up axis through the roll and the pitch
/// (<see cref="GroundPoint"/>), the elevation log's point.</summary>
[TestFixture]
public class GroundPointTests
{
    private const double H = 3.2;

    [Test]
    public void On_level_ground_the_ground_is_straight_under_the_antenna()
    {
        var (e, n, up) = GroundPoint.FromAntenna(0.7, 0, 0, H);
        Assert.That(e, Is.EqualTo(0).Within(1e-12));
        Assert.That(n, Is.EqualTo(0).Within(1e-12));
        Assert.That(up, Is.EqualTo(-H).Within(1e-12));
    }

    [Test]
    public void Tilted_right_heading_north_the_ground_is_west_of_the_antenna()
    {
        // right side down: the roof leans right (east), the ground it stands over is to its left
        var (e, n, up) = GroundPoint.FromAntenna(0, 8, 0, H);
        Assert.That(e, Is.EqualTo(-H * Math.Sin(8 * Math.PI / 180)).Within(1e-9));
        Assert.That(n, Is.EqualTo(0).Within(1e-9));
        Assert.That(up, Is.EqualTo(-H * Math.Cos(8 * Math.PI / 180)).Within(1e-9));
    }

    [Test]
    public void Nose_up_heading_east_the_ground_is_east_of_the_antenna()
    {
        // nose up: the roof leans back (west), the ground it stands over is ahead
        var (e, n, _) = GroundPoint.FromAntenna(Math.PI / 2, 0, 6, H);
        Assert.That(e, Is.EqualTo(H * Math.Sin(6 * Math.PI / 180)).Within(1e-9));
        Assert.That(n, Is.EqualTo(0).Within(1e-9));
    }

    [Test]
    public void The_roll_goes_the_way_the_antenna_to_pivot_transform_takes_it()
    {
        // AntennaToPivotTransform moves the pivot by sin(roll) * -height across the heading: the same place
        foreach (double heading in new[] { 0.0, 1.1, 2.5, 4.0, 5.5 })
        {
            var (e, n, _) = GroundPoint.FromAntenna(heading, 5, 0, H);
            double d = Math.Sin(5 * Math.PI / 180) * -H;
            Assert.That(e, Is.EqualTo(Math.Cos(-heading) * d).Within(1e-9));
            Assert.That(n, Is.EqualTo(Math.Sin(-heading) * d).Within(1e-9));
        }
    }

    [TestCase(88888.0)]
    [TestCase(-65535.0)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    [TestCase(46.0)]
    public void A_roll_or_pitch_that_is_no_reading_is_taken_as_0(double angle)
    {
        Assert.That(GroundPoint.Angle(angle), Is.EqualTo(0));
        var (e, n, up) = GroundPoint.FromAntenna(1.0, angle, angle, H);
        Assert.That(e, Is.EqualTo(0).Within(1e-12));
        Assert.That(n, Is.EqualTo(0).Within(1e-12));
        Assert.That(up, Is.EqualTo(-H).Within(1e-12));
    }

    [Test]
    public void Moving_a_latitude_and_longitude_moves_it_that_many_metres()
    {
        var (lat, lon) = GroundPoint.Move(45.0, 7.0, 1.0, 1.0);
        // at 45°: a degree of latitude about 111 132 m, of longitude about 78 847 m
        Assert.That((lat - 45.0) * 111132.95, Is.EqualTo(1.0).Within(0.001));
        Assert.That((lon - 7.0) * 78846.8, Is.EqualTo(1.0).Within(0.001));
    }
}
