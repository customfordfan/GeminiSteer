// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>The quick buttons on the bottom bar (fork only): one bit and one key each, saved by key, five at most, none by
/// definition, and no A+ among them.</summary>
[TestFixture]
public class QuickButtonsTests
{
    [Test]
    public void Every_quick_button_has_a_bit_and_a_key_of_its_own()
    {
        var all = QuickButtons.All;
        Assert.Multiple(() =>
        {
            Assert.That(all.Select(x => x.Key), Is.Unique);
            Assert.That(all.Select(x => x.Button), Is.Unique);
            foreach (var x in all)
                Assert.That(System.Numerics.BitOperations.PopCount((uint)x.Button), Is.EqualTo(1), x.Key);
            Assert.That(all.Select(x => x.Button), Is.EquivalentTo(Enum.GetValues<QuickButton>().Where(b => b != QuickButton.None)),
                "every QuickButton is on the page");
        });
    }

    [Test]
    public void The_straight_line_is_Drive_AB_and_there_is_no_A_plus()
    {
        // A line made in one press takes the heading of that moment, and an installer's customers made crooked lines with
        // it (20 Dec 2026): the straight quick button is Drive AB, where the operator presses A and then B.
        Assert.Multiple(() =>
        {
            Assert.That(QuickButtons.All[0].Key, Is.EqualTo("driveAB"));
            Assert.That(QuickButtons.Find("aPlus"), Is.Null);
            Assert.That(QuickButtons.All.Select(x => x.Key), Has.None.StartsWith("latLon"));
        });
    }

    [Test]
    public void None_by_definition()
    {
        Assert.That(new ConfigurationStore().ForkExtras.QuickButtons, Is.EqualTo(QuickButton.None));
    }

    [Test]
    public void They_are_saved_by_key_in_the_bars_order_and_five_at_most_are_read()
    {
        var set = QuickButton.Tracks | QuickButton.DriveAB | QuickButton.BoundaryCurve;
        Assert.Multiple(() =>
        {
            Assert.That(QuickButtons.ToKeys(set), Is.EqualTo(new[] { "driveAB", "boundaryCurve", "tracks" }));
            Assert.That(QuickButtons.FromKeys(QuickButtons.ToKeys(set)), Is.EqualTo(set));
            Assert.That(QuickButtons.FromKeys(new[] { "tracks", "noSuchButton" }), Is.EqualTo(QuickButton.Tracks));
            Assert.That(QuickButtons.FromKeys(null), Is.EqualTo(QuickButton.None));
            var every = QuickButtons.FromKeys(QuickButtons.All.Select(x => x.Key));
            Assert.That(QuickButtons.Count(every), Is.EqualTo(QuickButtons.MostShown));
            Assert.That(every, Is.EqualTo(QuickButton.DriveAB | QuickButton.RecordCurve | QuickButton.BoundaryCurve
                | QuickButton.LongestEdge | QuickButton.DrawStraight), "the first five in the bar's order");
            Assert.That(QuickButtons.Describe(QuickButton.None), Is.EqualTo("none"));
            Assert.That(QuickButtons.Describe(QuickButton.Tracks | QuickButton.DriveAB), Is.EqualTo("Drive AB, Tracks"));
        });
    }

    [Test]
    public void The_store_takes_only_quick_buttons()
    {
        var store = new ConfigurationStore();
        store.ForkExtras.QuickButtons = QuickButton.DriveAB | QuickButton.Tracks;
        Assert.That(store.ForkExtras.QuickButtons, Is.EqualTo(QuickButton.DriveAB | QuickButton.Tracks));
        Assert.That(SettingRules.For(typeof(ForkExtrasConfig), nameof(ForkExtrasConfig.QuickButtons)), Is.Not.Null,
            "every setting has its rule");
    }
}
