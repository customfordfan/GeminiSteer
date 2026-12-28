// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels.Wizards.SteerWizard;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>The steer wizard's implement GPS step is in the wizard and is shown only while Implement GPS is on.</summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class ImplementGpsWizardStepTests
{
    [Test]
    public void The_step_is_skipped_unless_Implement_GPS_is_on()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var cfg = Substitute.For<IConfigurationService>();
        cfg.Store.Returns(ConfigurationStore.Instance);
        var step = new ImplementGpsStepViewModel(cfg);

        Assert.That(step.ShouldSkip, Is.True);
        ConfigurationStore.Instance.Connections.ImplementGpsEnabled = true;
        Assert.That(step.ShouldSkip, Is.False);
    }
}
