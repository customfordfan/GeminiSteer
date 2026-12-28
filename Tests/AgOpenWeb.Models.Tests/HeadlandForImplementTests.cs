// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Headland;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The headland offered to an implement with none of its own in a field (fork only): whole passes of its width,
/// the ends holding its U-turn (distance from the boundary plus twice the radius), one pass at the sides.
/// </summary>
[TestFixture]
public class HeadlandForImplementTests
{
    [Test]
    public void A_3_m_drill_with_an_8_m_U_turn_radius_gets_6_passes_at_the_ends_and_1_at_the_sides()
    {
        // The tester's drill (Eucaliptal, 3 Dec 2026): his own rule for it is 18 m at the ends.
        var w = HeadlandForImplement.Offer(passWidth: 3, uTurnRadius: 8, distanceFromBoundary: 2);
        Assert.That(w, Is.EqualTo(new HeadlandForImplement.Widths(18, 3, 6, 1)));
    }

    [Test]
    public void The_ends_are_rounded_up_to_whole_passes()
    {
        // An 8 m boom, radius 5.4 m, 1.5 m from the boundary: 12.3 m of room is 2 passes, 16 m.
        var w = HeadlandForImplement.Offer(passWidth: 8, uTurnRadius: 5.4, distanceFromBoundary: 1.5);
        Assert.Multiple(() =>
        {
            Assert.That(w.EndPasses, Is.EqualTo(2));
            Assert.That(w.Ends, Is.EqualTo(16).Within(1e-9));
            Assert.That(w.Sides, Is.EqualTo(8));
        });
    }

    [Test]
    public void A_room_a_hair_over_whole_passes_is_not_one_pass_more()
    {
        Assert.That(HeadlandForImplement.PassesFor(18.004, 3), Is.EqualTo(6));
        Assert.That(HeadlandForImplement.PassesFor(18.2, 3), Is.EqualTo(7));
    }

    [Test]
    public void Settings_that_are_no_length_give_one_pass()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HeadlandForImplement.PassesFor(double.NaN, 3), Is.EqualTo(1));
            Assert.That(HeadlandForImplement.PassesFor(10, 0), Is.EqualTo(1));
            Assert.That(HeadlandForImplement.PassesFor(10, double.PositiveInfinity), Is.EqualTo(1));
            Assert.That(HeadlandForImplement.TurnRoom(double.NaN, -2), Is.EqualTo(0));
        });
    }
}
