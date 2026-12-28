// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Pipeline;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The curvature the tractor drives, measured from its own fixes (<see cref="DrivenCurvature"/>), and the look-ahead
/// of the fence and hard obstacle guards with the wheels turning over it (<see cref="HardFenceGuard.Steering"/>; fork
/// only).
/// </summary>
[TestFixture]
public class DrivenCurvatureTests
{
    private static double Rad(double deg) => deg * Math.PI / 180;

    // Fixes every step metres round a circle of radius r (+ right, - left), heading north at the origin.
    private static DrivenCurvature Round(double r, double step, int fixes, double heading0 = 0)
    {
        var driven = new DrivenCurvature();
        double e = 0, n = 0, h = heading0;
        for (int i = 0; i < fixes; i++)
        {
            driven.Add(e, n, h);
            double h1 = h + step / r;
            e += r * (Math.Cos(h) - Math.Cos(h1));
            n += r * (Math.Sin(h1) - Math.Sin(h));
            h = h1;
        }
        return driven;
    }

    [Test]
    public void A_circle_driven_reads_its_curvature_and_the_wheels_that_drive_it()
    {
        // The way between two fixes is the straight line (a chord), a hair under the arc.
        Assert.Multiple(() =>
        {
            Assert.That(Round(10, 0.4, 10).Curvature, Is.EqualTo(0.1).Within(1e-4), "right");
            Assert.That(Round(-10, 0.4, 10).Curvature, Is.EqualTo(-0.1).Within(1e-4), "left");
            Assert.That(Round(10, 0.4, 10).WheelAngleDeg(2.9), Is.EqualTo(Math.Atan(0.29) * 180 / Math.PI).Within(0.01));
            Assert.That(Round(10, 0.4, 10).WheelAngleDeg(0), Is.NaN, "no wheelbase");
            Assert.That(Round(10, 0.4, 40, Rad(350)).Curvature, Is.EqualTo(0.1).Within(1e-4), "across north");
        });
    }

    [Test]
    public void A_straight_way_reads_none()
    {
        var driven = new DrivenCurvature();
        for (int i = 0; i < 10; i++) driven.Add(0.3 * i * Math.Sin(1), 0.3 * i * Math.Cos(1), 1);
        Assert.That(driven.Curvature, Is.EqualTo(0).Within(1e-12));
    }

    [Test]
    public void Under_half_a_metre_driven_no_curvature_is_read()
    {
        // Less than the window driven (the first fix, a tractor creeping): no number, and the guards look along the
        // angle asked, as before.
        Assert.Multiple(() =>
        {
            Assert.That(new DrivenCurvature().Curvature, Is.NaN, "no fix");
            Assert.That(Round(10, 0.2, 3).Curvature, Is.NaN, "0.4 m");
            Assert.That(Round(10, 0.2, 4).Curvature, Is.EqualTo(0.1).Within(1e-4), "0.6 m");
            Assert.That(Round(10, 0.01, 32).Curvature, Is.NaN, "32 fixes 1 cm apart: more than are kept");
        });
    }

    [Test]
    public void Backing_up_a_jump_or_a_heading_turned_round_starts_again()
    {
        Assert.Multiple(() =>
        {
            var reversing = Round(10, 0.4, 10);
            reversing.Add(1, 1, 0, reversing: true);
            Assert.That(reversing.Curvature, Is.NaN, "backing up");

            var jumped = Round(10, 0.4, 10);
            jumped.Add(50, 50, 0);
            Assert.That(jumped.Curvature, Is.NaN, "a jump of more than 2 m");

            var turned = new DrivenCurvature();
            turned.Add(0, 0, 0);
            turned.Add(0, 0.3, 0);
            turned.Add(0, 0.6, Math.PI);
            turned.Add(0, 0.3, Math.PI);
            Assert.That(turned.Curvature, Is.NaN, "the heading read the other way round");

            var nan = Round(10, 0.4, 10);
            nan.Add(double.NaN, 0, 0);
            Assert.That(nan.Curvature, Is.NaN, "a place that is no number");
        });
    }

    [Test]
    public void The_steering_turns_the_wheels_from_where_they_are_to_the_angle_asked_at_the_rate_given()
    {
        var s = HardFenceGuard.Steering.Towards(30, -20, 10, 2.9, 35);
        Assert.Multiple(() =>
        {
            Assert.That(s.IsConstant, Is.False);
            Assert.That(s.SettledAfter, Is.EqualTo(5).Within(1e-12), "50° at 10° a metre");
            Assert.That(s.CurvatureAt(0), Is.EqualTo(Math.Tan(Rad(30)) / 2.9).Within(1e-12), "where they are");
            Assert.That(s.CurvatureAt(2), Is.EqualTo(Math.Tan(Rad(10)) / 2.9).Within(1e-12), "on the way");
            Assert.That(s.CurvatureAt(5), Is.EqualTo(Math.Tan(Rad(-20)) / 2.9).Within(1e-12), "there");
            Assert.That(s.CurvatureAt(40), Is.EqualTo(Math.Tan(Rad(-20)) / 2.9).Within(1e-12), "and staying");
            Assert.That(HardFenceGuard.Steering.Towards(80, -20, 10, 2.9, 35).CurvatureAt(0),
                Is.EqualTo(Math.Tan(Rad(35)) / 2.9).Within(1e-12), "held to the lock");
        });
    }

    [Test]
    public void Wheels_not_known_or_turning_at_once_look_along_the_angle_asked_as_before()
    {
        double asked = HardFenceGuard.Curvature(-20, 2.9, 35);
        Assert.Multiple(() =>
        {
            foreach (var s in new[]
                     {
                         HardFenceGuard.Steering.Towards(double.NaN, -20, 10, 2.9, 35),
                         HardFenceGuard.Steering.Towards(30, -20, double.PositiveInfinity, 2.9, 35),
                         HardFenceGuard.Steering.Towards(30, -20, double.NaN, 2.9, 35),
                         HardFenceGuard.Steering.Towards(-20, -20, 10, 2.9, 35),
                     })
            {
                Assert.That(s.IsConstant, Is.True);
                Assert.That(s.CurvatureAt(3), Is.EqualTo(asked).Within(1e-12));
            }
            Assert.That(HardFenceGuard.Steering.Towards(30, -20, 0, 2.9, 35).CurvatureAt(10),
                Is.EqualTo(HardFenceGuard.Curvature(30, 2.9, 35)).Within(1e-12), "wheels that do not turn stay where they are");
            Assert.That(HardFenceGuard.Steering.Towards(30, -20, 10, 0, 35).CurvatureAt(0), Is.EqualTo(0), "no wheelbase");
            Assert.That(HardFenceGuard.Steering.Towards(30, double.NaN, 10, 2.9, 35).CurvatureAt(10), Is.EqualTo(0),
                "an angle asked that is no number is straight");
        });
    }

    // A fence 100 x 100 m round the origin, an 8 m front boom 4.5 m ahead of the pivot.
    private static readonly BoundaryPolygon Fence = new()
    {
        Points = { new BoundaryPoint(-50, -50, 0), new BoundaryPoint(50, -50, 0), new BoundaryPoint(50, 50, 0), new BoundaryPoint(-50, 50, 0) },
        IsHard = true,
    };

    [Test]
    public void Wheels_still_right_take_the_boom_out_where_the_angle_asked_brings_it_back()
    {
        // Heading north 5 m from the east fence, the boom's right end 1 m inside it, the line asking 20° left: looked
        // along the angle asked the end goes in; with the wheels still 25° right and turning 15°/s at 14 km/h (3.9° a
        // metre), the tractor goes on turning right for 6 m and the end goes out.
        var pivot = new Vec3(50 - 1 - 4, 0, 0);
        var centre = new Vec3(pivot.Easting, 4.5, 0);
        double perMetre = 15 / (14 / 3.6);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, 4, 7.8, pivot, HardFenceGuard.Curvature(-20, 2.9, 35)), Is.EqualTo(0),
                "along the angle asked");
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, 4, 7.8, pivot,
                HardFenceGuard.Steering.Towards(25, -20, perMetre, 2.9, 35)), Is.GreaterThan(HardFenceGuard.Margin), "from the wheels");
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, 4, 7.8, pivot,
                HardFenceGuard.Steering.Towards(-5, -20, perMetre, 2.9, 35)), Is.EqualTo(0), "wheels already left");
        });
    }

    [Test]
    public void Wheels_a_hair_from_the_angle_asked_look_along_the_same_curve()
    {
        // Driven on step by step, the pivot and a rigid or trailed implement end where the one curvature puts them.
        var pivot = new Vec3(50 - 1 - 4, 0, 0);
        var centre = new Vec3(pivot.Easting, 4.5, 0);
        var trail = new HardFenceGuard.Trail(new Models.Tool.ToolGeometry(Models.Tool.ToolMount.Trailing, Width: 6, Offset: 0,
            AttachX: -1.7, TrailingHitchLength: 4.15, TrailingToolToPivotLength: 0, TankTrailingHitchLength: 0));
        var behind = new Vec3(pivot.Easting, -1.7 - 4.15, 0);
        double k = HardFenceGuard.Curvature(15, 2.9, 35);
        var nearly = HardFenceGuard.Steering.Towards(15.0001, 15, 0.01, 2.9, 35);
        Assume.That(nearly.IsConstant, Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, 4, 4.4, pivot, nearly),
                Is.EqualTo(HardFenceGuard.HeadingOut(Fence, centre, 0, 4, 4.4, pivot, k)).Within(0.01), "rigid");
            Assert.That(HardFenceGuard.HeadingOut(Fence, behind, 0, 4, 20, pivot, nearly, trail),
                Is.EqualTo(HardFenceGuard.HeadingOut(Fence, behind, 0, 4, 20, pivot, k, trail)).Within(0.02), "trailed");
        });
    }
}
