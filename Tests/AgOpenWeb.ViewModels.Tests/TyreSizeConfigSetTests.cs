// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>A tractor's tyre size sent by a screen (<c>config.set|vehicle.rearTyre:...</c>, Vehicle › Wheels; fork only)
/// goes through the door every Vehicle &amp; Tool value goes through: what is not a size is refused with a message and
/// the size kept stays. Applied, the setting would have read it as nothing and the picture's own tyres would have
/// been drawn (Sourcery on fork #438: the Models test checked only the message).</summary>
[TestFixture]
public class TyreSizeConfigSetTests
{
    [TestCase("vehicle.rearTyre", "540/65", Description = "no rim")]
    [TestCase("vehicle.rearTyre", "big tyres")]
    [TestCase("vehicle.frontTyre", "18.4R38", Description = "inches: no side height")]
    public void What_is_not_a_size_is_refused_and_the_size_kept_stays(string key, string sent)
    {
        var store = Tractor();

        string? told = RemoteServerWiring.ApplyCheckedConfigSet(store, Substitute.For<IConfigurationService>(), key, sent);

        Assert.That(told, Does.StartWith("Not a tyre size: "));
        Assert.That(store.Vehicle.FrontTyre, Is.EqualTo("440/65R28"));
        Assert.That(store.Vehicle.RearTyre, Is.EqualTo("540/65R38"));
    }

    [Test]
    public void A_size_is_kept_as_written_and_nothing_is_the_pictures_own()
    {
        var store = Tractor();
        var cfg = Substitute.For<IConfigurationService>();

        Assert.That(RemoteServerWiring.ApplyCheckedConfigSet(store, cfg, "vehicle.rearTyre", "IF 650/65 R42 158D"), Is.Null);
        Assert.That(store.Vehicle.RearTyre, Is.EqualTo("650/65R42"));
        Assert.That(RemoteServerWiring.ApplyCheckedConfigSet(store, cfg, "vehicle.frontTyre", ""), Is.Null);
        Assert.That(store.Vehicle.FrontTyre, Is.EqualTo(""));
    }

    private static ConfigurationStore Tractor()
    {
        var store = new ConfigurationStore();
        store.Vehicle.FrontTyre = "440/65R28";
        store.Vehicle.RearTyre = "540/65R38";
        return store;
    }
}
