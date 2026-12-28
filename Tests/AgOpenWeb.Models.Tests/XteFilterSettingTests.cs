// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Models.Configuration;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>Fork: the XTE display filter's two settings (Fork Extras › XTE display filter, js/xte-filter.js), kept with
/// the vehicle's AutoSteer settings beside the light bar's own. The page only reads them: nothing goes to the module and
/// nothing the host steers or records changes.</summary>
[TestFixture]
public class XteFilterSettingTests
{
    [Test]
    public void They_are_1_5_cm_and_2_s_by_definition_and_in_a_profile_saved_before_them()
    {
        var a = new AutoSteerConfig();
        Assert.That((a.XteFilterMinCm, a.XteFilterSeconds), Is.EqualTo((1.5, 2.0)));
        a.XteFilterMinCm = 3;
        a.XteFilterSeconds = 4;
        a.ApplyFromDto(JsonSerializer.Deserialize<AutoSteerConfigDto>("{}")!);
        Assert.That((a.XteFilterMinCm, a.XteFilterSeconds), Is.EqualTo((1.5, 2.0)));
    }

    [TestCase(0.0, 0.0)]
    [TestCase(1.5, 2.0)]
    [TestCase(AutoSteerConfig.MaxXteFilterMinCm, AutoSteerConfig.MaxXteFilterSeconds)]
    public void From_0_to_5_is_taken(double cm, double s)
    {
        var a = new AutoSteerConfig { XteFilterMinCm = cm, XteFilterSeconds = s };
        Assert.That((a.XteFilterMinCm, a.XteFilterSeconds), Is.EqualTo((cm, s)));
    }

    // Outside 0 to 5, or no number, the setting keeps what it had (#1099's rule).
    [TestCase(-0.5)]
    [TestCase(5.5)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void Any_other_is_refused_and_the_setting_kept(double set)
    {
        var store = new ConfigurationStore();
        store.AutoSteer.XteFilterMinCm = 2;
        store.AutoSteer.XteFilterSeconds = 3;
        using var sent = SettingSource.Command(store, "test");
        store.AutoSteer.XteFilterMinCm = set;
        store.AutoSteer.XteFilterSeconds = set;
        Assert.That((store.AutoSteer.XteFilterMinCm, store.AutoSteer.XteFilterSeconds), Is.EqualTo((2.0, 3.0)));
        Assert.That(sent.Refused, Has.Count.EqualTo(2));
    }

    [Test]
    public void They_round_trip_through_the_profile_and_go_back_on_a_reset()
    {
        var json = JsonSerializer.Serialize(new AutoSteerConfig { XteFilterMinCm = 2.5, XteFilterSeconds = 1.2 }.ToDto());
        var b = new AutoSteerConfig();
        b.ApplyFromDto(JsonSerializer.Deserialize<AutoSteerConfigDto>(json)!);
        Assert.That((b.XteFilterMinCm, b.XteFilterSeconds), Is.EqualTo((2.5, 1.2)));

        b.ResetToDefaults();
        Assert.That((b.XteFilterMinCm, b.XteFilterSeconds), Is.EqualTo((1.5, 2.0)));
    }
}
