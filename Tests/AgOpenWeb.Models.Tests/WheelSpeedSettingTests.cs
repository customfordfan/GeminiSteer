// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Models.Configuration;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>Fork: how fast the steering turns the wheels (°/s), measured by Tune steering and kept in the vehicle
/// profile's AutoSteer settings for the warning to slow down before a U-turn. Nothing of it goes to the module.</summary>
[TestFixture]
public class WheelSpeedSettingTests
{
    [Test]
    public void It_is_0_not_measured_by_definition_and_in_a_profile_saved_before_it()
    {
        Assert.That(new AutoSteerConfig().WheelSpeedDegS, Is.EqualTo(0));
        var a = new AutoSteerConfig { WheelSpeedDegS = 25 };
        a.ApplyFromDto(JsonSerializer.Deserialize<AutoSteerConfigDto>("{}")!);
        Assert.That(a.WheelSpeedDegS, Is.EqualTo(0));
    }

    [TestCase(24.0)]
    [TestCase(0.0)]
    [TestCase(AutoSteerConfig.MaxWheelSpeedDegS)]
    public void A_speed_from_0_to_90_is_taken(double set)
    {
        Assert.That(new AutoSteerConfig { WheelSpeedDegS = set }.WheelSpeedDegS, Is.EqualTo(set));
    }

    // Outside 0 to 90, or no number, the setting keeps what it had (#1099's rule; it was held there before).
    [TestCase(-3.0)]
    [TestCase(400.0)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void Any_other_is_refused_and_the_speed_kept(double set)
    {
        var store = new ConfigurationStore();
        store.AutoSteer.WheelSpeedDegS = 24;
        using var sent = SettingSource.Command(store, "test");
        store.AutoSteer.WheelSpeedDegS = set;
        Assert.That(store.AutoSteer.WheelSpeedDegS, Is.EqualTo(24));
        Assert.That(sent.Refused, Has.Count.EqualTo(1));
    }

    [Test]
    public void It_round_trips_through_the_profile_and_goes_back_to_0_on_a_reset()
    {
        var json = JsonSerializer.Serialize(new AutoSteerConfig { WheelSpeedDegS = 24.5 }.ToDto());
        var b = new AutoSteerConfig();
        b.ApplyFromDto(JsonSerializer.Deserialize<AutoSteerConfigDto>(json)!);
        Assert.That(b.WheelSpeedDegS, Is.EqualTo(24.5));

        b.ResetToDefaults();
        Assert.That(b.WheelSpeedDegS, Is.EqualTo(0));
    }
}
