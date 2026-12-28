// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The Vehicle &amp; Tool picker's commands through the wiring's door (<c>RemoteServerWiring.ApplyProfileCommand</c>,
/// what a screen's <c>profile.*</c> reaches): a pair loaded is in the app's log under <c>Profiles</c>, with the command
/// and the pair before it. The picker's own test gives it a log itself, so it would pass with the wiring giving none
/// (Sourcery on fork #598). Fork only.
/// </summary>
[TestFixture]
public class ProfileCommandLogTests
{
    [Test]
    public void A_pair_loaded_from_a_screen_is_in_the_app_s_log_with_the_command_and_the_pair_before_it()
    {
        var store = new ConfigurationStore { ActiveVehicleProfileName = "Puma 180", ActiveToolProfileName = "Barra pulverizador" };
        var cfg = Substitute.For<IConfigurationService>();
        cfg.GetAvailableProfiles().Returns(new[] { "Puma 180", "Maxxum 135" });
        cfg.GetAvailableToolProfiles().Returns(new[] { "Barra pulverizador", "Gaspardo Diretta" });
        cfg.LoadProfiles(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
        {
            store.ActiveVehicleProfileName = call.ArgAt<string>(0);
            store.ActiveToolProfileName = call.ArgAt<string>(1);
            return true;
        });
        var lines = new List<string>();
        using var services = new ServiceCollection()
            .AddSingleton(store)
            .AddLogging(b => b.AddProvider(new ListProvider(lines)).SetMinimumLevel(LogLevel.Trace))
            .BuildServiceProvider();

        Assert.That(RemoteServerWiring.ApplyProfileCommand(services, cfg, "profile.configureTool", "Gaspardo Diretta"), Is.Null);
        Assert.That(RemoteServerWiring.ApplyProfileCommand(services, cfg, "profile.load", "Maxxum 135\tGaspardo Diretta"), Is.Null);

        Assert.That(lines, Is.EqualTo(new[]
        {
            "Profiles: [Profile] profile.configureTool: Puma 180 / Gaspardo Diretta loaded (was Puma 180 / Barra pulverizador)",
            "Profiles: [Profile] profile.load: Maxxum 135 / Gaspardo Diretta loaded (was Puma 180 / Gaspardo Diretta)",
        }));
    }

    private sealed class ListProvider(List<string> into) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(categoryName, into);
        public void Dispose() { }
    }

    private sealed class ListLogger(string category, List<string> into) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => into.Add(category + ": " + formatter(state, exception));
    }
}
