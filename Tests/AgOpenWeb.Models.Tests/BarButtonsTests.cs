// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>The buttons the Bar Buttons page can hide (fork only): one bit and one key each, saved by key.</summary>
[TestFixture]
public class BarButtonsTests
{
    [Test]
    public void Every_button_has_a_bit_and_a_key_of_its_own_and_a_bar()
    {
        var all = BarButtons.All;
        Assert.Multiple(() =>
        {
            Assert.That(all.Select(x => x.Key), Is.Unique);
            Assert.That(all.Select(x => x.Button), Is.Unique);
            foreach (var x in all)
            {
                Assert.That(System.Numerics.BitOperations.PopCount((uint)x.Button), Is.EqualTo(1), x.Key);
                Assert.That(x.Bar, Is.AnyOf(BarButtons.Bottom, BarButtons.Right, BarButtons.Left), x.Key);
            }
            Assert.That(all.Select(x => x.Button), Is.EquivalentTo(Enum.GetValues<BarButton>().Where(b => b != BarButton.None)),
                "every BarButton is on the page");
        });
    }

    [Test]
    public void The_buttons_hidden_are_saved_by_key_and_a_key_taken_out_since_is_left_out()
    {
        var set = BarButton.TramLines | BarButton.Contour | BarButton.NetworkIo;
        Assert.Multiple(() =>
        {
            Assert.That(BarButtons.ToKeys(set), Is.EqualTo(new[] { "tramLines", "contour", "network" }));
            Assert.That(BarButtons.FromKeys(BarButtons.ToKeys(set)), Is.EqualTo(set));
            Assert.That(BarButtons.FromKeys(new[] { "tramLines", "noSuchButton" }), Is.EqualTo(BarButton.TramLines));
            Assert.That(BarButtons.FromKeys(null), Is.EqualTo(BarButton.None));
            Assert.That(BarButtons.Describe(BarButton.None), Is.EqualTo("none"));
            Assert.That(BarButtons.Describe(BarButton.Flags | BarButton.TramLines), Is.EqualTo("Flags, Tram lines"));
        });
    }
}
