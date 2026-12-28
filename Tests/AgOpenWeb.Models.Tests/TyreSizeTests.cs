// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Models.Tests;

/// <summary>A tractor's tyre sizes (Vehicle > Wheels; fork only) are read as they are written on the tyre, and give
/// the width and outside diameter the map draws. The tester's two tractors (1 Dec 2026) are the cases.</summary>
[TestFixture]
public class TyreSizeTests
{
    [TestCase("440/65R28", 440, 65, 28, 0.44, 1.283, Description = "Maxxum front")]
    [TestCase("540/65R38", 540, 65, 38, 0.54, 1.667, Description = "Maxxum rear")]
    [TestCase("600/65r28", 600, 65, 28, 0.60, 1.491, Description = "Puma front, as he typed it")]
    [TestCase("650/65r42", 650, 65, 42, 0.65, 1.912, Description = "Puma rear, as he typed it")]
    public void A_size_gives_the_width_and_the_outside_diameter(string text, int width, int aspect, double rim,
        double widthM, double diameterM)
    {
        Assert.That(TyreSize.TryParse(text, out var size), Is.True);
        Assert.That(size, Is.EqualTo(new TyreSize(width, aspect, rim)));
        Assert.That(size.WidthM, Is.EqualTo(widthM).Within(1e-9));
        Assert.That(size.DiameterM, Is.EqualTo(diameterM).Within(0.001));
    }

    [TestCase("540/65R38", "540/65R38")]
    [TestCase(" 540 / 65 R 38 ", "540/65R38")]
    [TestCase("540/65 R38", "540/65R38")]
    [TestCase("540 65 R38", "540/65R38", Description = "a space for the slash")]
    [TestCase("IF 650/65 R42 158D", "650/65R42", Description = "the prefix and the load and speed")]
    [TestCase("VF650/65R42", "650/65R42")]
    [TestCase("600/65-28", "600/65R28")]
    [TestCase("710/70R38.5", "710/70R38.5")]
    [TestCase("710/70R38,5", "710/70R38.5", Description = "a decimal comma")]
    public void A_size_is_kept_as_it_is_written(string text, string kept)
    {
        Assert.That(TyreSize.Normalise(text), Is.EqualTo(kept));
    }

    [TestCase("", "")]
    [TestCase("   ", "")]
    [TestCase(null, "")]
    public void Nothing_is_the_pictures_own_tyres(string? text, string kept)
    {
        Assert.That(TyreSize.Normalise(text), Is.EqualTo(kept));
    }

    [TestCase("18.4R38", Description = "inches: no side height")]
    [TestCase("540/65R", Description = "no rim")]
    [TestCase("540", Description = "a width only")]
    [TestCase("540/65R380")]
    [TestCase("5400/65R38", Description = "5.4 m wide")]
    [TestCase("540/15R38", Description = "a side lower than any tyre's")]
    [TestCase("540/65R60", Description = "a rim larger than any tractor's")]
    [TestCase("big tyres")]
    public void What_is_not_a_size_is_refused(string text)
    {
        Assert.That(TyreSize.TryParse(text, out _), Is.False);
        Assert.That(TyreSize.Normalise(text), Is.Null);
    }

    [Test]
    public void The_vehicle_keeps_a_size_or_nothing()
    {
        var v = new VehicleConfig { FrontTyre = "440/65 r28", RearTyre = "540/65R38" };
        Assert.That(v.FrontTyre, Is.EqualTo("440/65R28"));
        Assert.That(v.RearTyre, Is.EqualTo("540/65R38"));
        v.RearTyre = "big tyres";
        Assert.That(v.RearTyre, Is.EqualTo(""), "what is not a size draws the picture's own");
    }

    // The size kept staying is held where a screen's value is applied (TyreSizeConfigSetTests, ViewModels).
    [Test]
    public void A_screen_that_sends_what_is_not_a_size_is_told()
    {
        var store = new ConfigurationStore();
        store.Vehicle.RearTyre = "540/65R38";
        Assert.That(VehicleToolLimits.Check("vehicle.rearTyre", "540/65", store),
            Does.StartWith("Not a tyre size: 540/65."));
        Assert.That(VehicleToolLimits.Check("vehicle.rearTyre", "650/65R42", store), Is.Null);
        Assert.That(VehicleToolLimits.Check("vehicle.frontTyre", "", store), Is.Null, "nothing: the picture's own");
    }
}
