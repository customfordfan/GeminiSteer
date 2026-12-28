// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Track;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>Where the implement's working centre is on the field's plane, from the model's and the implement GPS's pose
/// (<see cref="ImplementRecordingPlace"/>): the point a line is recorded from when the operator chooses the implement.</summary>
[TestFixture]
public class ImplementRecordingPlaceTests
{
    [Test]
    public void Facing_north_right_is_east_and_ahead_is_north()
    {
        var p = ImplementRecordingPlace.Place(100, 200, 0, acrossM: 0.5, alongM: 0.2, headingDiffDeg: 0);
        Assert.Multiple(() =>
        {
            Assert.That(p.Easting, Is.EqualTo(100.5).Within(1e-9));
            Assert.That(p.Northing, Is.EqualTo(200.2).Within(1e-9));
            Assert.That(p.HeadingRad, Is.EqualTo(0).Within(1e-9));
        });
    }

    [Test]
    public void Facing_east_right_is_south_and_ahead_is_east()
    {
        var p = ImplementRecordingPlace.Place(100, 200, Math.PI / 2, acrossM: 0.5, alongM: 0.2, headingDiffDeg: 0);
        Assert.Multiple(() =>
        {
            Assert.That(p.Easting, Is.EqualTo(100.2).Within(1e-9));
            Assert.That(p.Northing, Is.EqualTo(199.5).Within(1e-9));
        });
    }

    [Test]
    public void The_implements_own_heading_is_the_models_turned_by_the_difference_and_kept_in_one_turn()
    {
        var p = ImplementRecordingPlace.Place(0, 0, 359 * Math.PI / 180, 0, 0, headingDiffDeg: 3);
        Assert.That(p.HeadingRad * 180 / Math.PI, Is.EqualTo(2).Within(1e-9));
        var q = ImplementRecordingPlace.Place(0, 0, 1 * Math.PI / 180, 0, 0, headingDiffDeg: -3);
        Assert.That(q.HeadingRad * 180 / Math.PI, Is.EqualTo(358).Within(1e-9));
    }

    [Test]
    public void No_slip_puts_the_implement_on_the_models_working_centre()
    {
        var p = ImplementRecordingPlace.Place(12.5, -7.25, 1.1, 0, 0, 0);
        Assert.Multiple(() =>
        {
            Assert.That(p.Easting, Is.EqualTo(12.5).Within(1e-12));
            Assert.That(p.Northing, Is.EqualTo(-7.25).Within(1e-12));
        });
    }
}
