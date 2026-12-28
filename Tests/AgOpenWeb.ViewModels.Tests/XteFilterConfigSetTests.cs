// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>Fork: the XTE display filter's two settings (js/xte-filter.js) come from a screen as <c>config.set</c> and are
/// saved at once with the light bar's own settings, in the vehicle's AutoSteer file; a value out of 0 to 5 is refused
/// (SettingRefusalCommandTests holds every key to that), the setting kept.</summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class XteFilterConfigSetTests
{
    private ConfigurationStore _store = null!;
    private IConfigurationService _cfg = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);
        _cfg = Substitute.For<IConfigurationService>();
        _cfg.Store.Returns(_store);
    }

    [Test]
    public void A_good_value_is_taken_and_saved_with_the_light_bars_settings()
    {
        Assert.That(RemoteServerWiring.ApplyCheckedConfigSet(_store, _cfg, "autosteer.xteFilterMinCm", "2.5"), Is.Null);
        Assert.That(RemoteServerWiring.ApplyCheckedConfigSet(_store, _cfg, "autosteer.xteFilterSeconds", "0"), Is.Null);
        Assert.That((_store.AutoSteer.XteFilterMinCm, _store.AutoSteer.XteFilterSeconds), Is.EqualTo((2.5, 0.0)));
        _cfg.Received(2).SaveAutoSteerDisplaySettings();
        _cfg.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>());
    }

    [Test]
    public void A_value_out_of_range_is_refused_and_the_setting_kept()
    {
        Assert.That(RemoteServerWiring.ApplyCheckedConfigSet(_store, _cfg, "autosteer.xteFilterSeconds", "9"), Is.Not.Null.And.Not.Empty);
        Assert.That(_store.AutoSteer.XteFilterSeconds, Is.EqualTo(2.0));
    }
}
