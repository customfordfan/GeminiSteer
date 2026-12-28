// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.ViewModels.Wizards.SteerWizard;

/// <summary>
/// The implement GPS step (fork only): the antenna's place on the implement and its roll zero, set where the
/// tractor's own antenna and roll are set. Shown only while Network IO › Implement GPS is on. The page draws it from the
/// Status frame's implement GPS block and sends the same commands the Tool › Implement GPS tab does, so this step holds
/// no values of its own.
/// </summary>
public class ImplementGpsStepViewModel : WizardStepViewModel
{
    private readonly IConfigurationService _configService;

    public ImplementGpsStepViewModel(IConfigurationService configService) => _configService = configService;

    public override string Title => "Implement GPS";

    public override string Description =>
        "Set where the implement's GPS antenna is, then its roll zero.";

    /// <summary>Skipped unless an implement GPS is in use.</summary>
    public override bool ShouldSkip => !_configService.Store.Connections.ImplementGpsEnabled;
}
