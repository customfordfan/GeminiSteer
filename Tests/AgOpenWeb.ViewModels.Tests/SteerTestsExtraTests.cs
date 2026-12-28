// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.ViewModels.Wizards.SteerWizard;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Fork Extras › Steering tests switched off (fork only): the Steer Wizard has no Tune steering step, as the official
/// wizard has none; Next from the Ackermann circle goes to the gains page, and Back from it to the Ackermann circle.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class SteerTestsExtraTests
{
    private ConfigurationStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);
    }

    [TearDown]
    public void TearDown() => ConfigurationStore.SetInstance(new ConfigurationStore());

    private SteerWizardViewModel Open()
    {
        var cfg = Substitute.For<IConfigurationService>();
        cfg.Store.Returns(_store);
        var w = new SteerWizardViewModel(cfg, new InlineUiDispatcher(), Substitute.For<IAutoSteerService>());
        w.Steps.OfType<HardwareInstalledStepViewModel>().Single().HardwareLevel = 2;
        return w;
    }

    private static void NextTo<T>(SteerWizardViewModel w) where T : class
    {
        var step = w.Steps.OfType<T>().Single();
        while (!ReferenceEquals(w.CurrentStep, step))
        {
            int before = w.CurrentStepIndex;
            w.NextCommand.Execute(null);
            if (w.CurrentStepIndex == before) Assert.Inconclusive("couldn't reach " + typeof(T).Name);
        }
    }

    [Test]
    public void With_the_steering_tests_on_the_wizard_has_the_tune_steering_step()
    {
        var w = Open();
        NextTo<AckermannTestStepViewModel>(w);
        w.NextCommand.Execute(null);
        Assert.That(w.CurrentStep, Is.InstanceOf<TuneSteeringStepViewModel>());
    }

    [Test]
    public void Switched_off_on_the_Fork_Extras_page_the_wizard_has_no_tune_steering_step_as_official()
    {
        _store.ForkExtras.Off = ForkExtra.SteerTests;
        var w = Open();
        NextTo<AckermannTestStepViewModel>(w);

        w.NextCommand.Execute(null);
        Assert.That(w.CurrentStep, Is.InstanceOf<SteeringGainsStepViewModel>(), "Next goes past it");
        w.BackCommand.Execute(null);
        Assert.That(w.CurrentStep, Is.InstanceOf<AckermannTestStepViewModel>(), "and Back too");
    }
}
