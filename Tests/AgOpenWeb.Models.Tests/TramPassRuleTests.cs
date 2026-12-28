// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Guidance;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// Which passes the map highlights as tram passes (fork only; Tool › Tram › Highlight tram passes): one in every tram
/// width over the pass width, counted from the first highlighted pass, on both sides of the line.
/// </summary>
[TestFixture]
public class TramPassRuleTests
{
    [Test]
    public void One_pass_in_every_tram_width_over_the_pass_width_is_a_tram_pass()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TramPassRule.Every(24, 3), Is.EqualTo(8), "a 3 m drill and a 24 m sprayer");
            Assert.That(TramPassRule.Every(21, 3), Is.EqualTo(7), "and a 21 m one");
            Assert.That(TramPassRule.Every(24, 2.95), Is.EqualTo(8), "the nearest whole number");
            Assert.That(TramPassRule.IsWhole(24, 3), Is.True);
            Assert.That(TramPassRule.IsWhole(24, 2.95), Is.False, "24 / 2.95 = 8.14 passes: not whole");
            Assert.That(TramPassRule.IsWhole(24, 2.999), Is.True, "within 2 % of a pass");
            Assert.That(TramPassRule.Every(4, 3), Is.EqualTo(0), "under two passes: nothing to highlight");
            Assert.That(TramPassRule.Every(24, 0), Is.EqualTo(0));
            Assert.That(TramPassRule.Every(double.NaN, 3), Is.EqualTo(0));
            Assert.That(TramPassRule.Every(24, double.PositiveInfinity), Is.EqualTo(0));
            Assert.That(TramPassRule.Every(-24, 3), Is.EqualTo(0));
            Assert.That(TramPassRule.Every(10_000, 1), Is.EqualTo(0), "more than 999 passes apart is no setting");
        });
    }

    [Test]
    public void The_passes_are_counted_from_the_first_on_both_sides_of_the_line()
    {
        // First tram pass 1R (pass 0), every 8th: 1R, 9R, 17R and 8L, 16L.
        int[] passes = Enumerable.Range(-20, 41).Where(q => TramPassRule.IsTramPass(q, 1, 8)).ToArray();
        Assert.That(passes.Select(TramPassRule.Label), Is.EqualTo(new[] { "16L", "8L", "1R", "9R", "17R" }));

        // First 3 (3R): 3R, 11R and 6L, 14L.
        passes = Enumerable.Range(-20, 41).Where(q => TramPassRule.IsTramPass(q, 3, 8)).ToArray();
        Assert.That(passes.Select(TramPassRule.Label), Is.EqualTo(new[] { "14L", "6L", "3R", "11R", "19R" }));
        Assert.That(TramPassRule.IsTramPass(5, 1, 0), Is.False, "nothing with no tram passes");
    }

    [Test]
    public void The_pass_shown_gives_the_first_pass_that_makes_it_a_tram_pass()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TramPassRule.FirstFor(10, 8), Is.EqualTo(3), "11R: the first is 3R");
            Assert.That(TramPassRule.IsTramPass(10, TramPassRule.FirstFor(10, 8), 8), Is.True);
            Assert.That(TramPassRule.FirstFor(-6, 8), Is.EqualTo(3), "6L: 3R as well, 8 passes on");
            Assert.That(TramPassRule.FirstFor(0, 8), Is.EqualTo(1), "1R");
            Assert.That(TramPassRule.FirstFor(-1, 8), Is.EqualTo(8), "1L: 8R");
            Assert.That(TramPassRule.FirstFor(int.MinValue, 8), Is.InRange(1, 8), "no overflow");
        });
    }

    [Test]
    public void Near_the_pass_shown_three_tram_widths_either_side_and_not_the_pass_shown()
    {
        var near = new List<int> { 99 };
        TramPassRule.Near(3, 1, 8, near);
        Assert.That(near, Is.EqualTo(new[] { -16, -8, 0, 8, 16, 24 }), "pass 3 (4R): within 24 passes, in order across");

        TramPassRule.Near(8, 1, 8, near);
        Assert.That(near, Does.Not.Contain(8), "the pass shown is told apart");
        Assert.That(near, Is.EqualTo(new[] { -16, -8, 0, 16, 24, 32 }));

        TramPassRule.Near(8, 1, 0, near);
        Assert.That(near, Is.Empty, "nothing with no tram passes");
    }
}
