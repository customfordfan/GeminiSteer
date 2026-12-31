// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The container the heads build: <see cref="BackendServices.AddBackendServices"/> with what a
/// head adds of its own (here stand-ins), the real graph that every other view model test
/// replaces with a builder of stand-ins. Each registration resolves, the view model is built
/// from it once, and <see cref="WebBackend.WireCrossServices"/> runs on it. Nothing is started
/// (that opens the UDP port).
/// </summary>
[TestFixture]
[NonParallelizable] // the backend's state lease sets the statics (ConfigurationStore.Instance)
public class BackendServicesTests
{
    private string _dataRoot = null!;
    private string? _dataRootBefore;

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-backend-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot); // not the developer's own settings
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private static ServiceProvider Build(Action<IServiceCollection>? standIns = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBackendServices();
        // What each head registers of its own.
        services.AddSingleton<ILocalNetworkInfoProvider, SystemLocalNetworkInfoProvider>();
        services.AddSingleton<AgOpenWeb.Services.Network.INetworkWatcher, AgOpenWeb.Services.Network.NetworkWatcher>();
        services.AddSingleton<IBatteryService, AgOpenWeb.Services.Battery.NullBatteryService>();
        standIns?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Test]
    public void Every_shared_registration_resolves()
    {
        var shared = new ServiceCollection().AddBackendServices();
        using var sp = Build();
        // Fork: the U-turn planner is registered always and is none with it switched off, as here (its own test, below).
        foreach (var d in shared.Where(d => !d.ServiceType.ContainsGenericParameters
                     && d.ServiceType != typeof(AgOpenWeb.Services.YouTurn.TurnPlannerService)))
            Assert.That(sp.GetService(d.ServiceType), Is.Not.Null, d.ServiceType.FullName);
    }

    [Test]
    public void The_view_model_is_built_once_from_the_real_services()
    {
        using var sp = Build();
        sp.GetRequiredService<ISettingsService>().Load();
        sp.GetRequiredService<IConfigurationService>().LoadAppSettings();
        sp.GetRequiredService<IPersistentStateService>().Load();
        WebBackend.WireCrossServices(sp);

        var vm = sp.GetRequiredService<MainViewModel>();
        Assert.That(sp.GetRequiredService<MainViewModel>(), Is.SameAs(vm), "one view model per backend");
        Assert.That(vm.State, Is.SameAs(sp.GetRequiredService<AgOpenWeb.Models.State.ApplicationState>()),
            "the view model shows the backend's state");
    }

    /// <summary>
    /// Fork: <i>Sections and painting where it really is</i>. The control tick the container makes is given the
    /// implement's turn registered in the container (an optional parameter of its constructor), the same one the implement
    /// GPS service sets: given none, the tick would place the sections by the model whatever the option says (Sourcery on
    /// fork #654).
    /// </summary>
    [Test]
    public void The_control_tick_places_the_sections_by_the_turn_the_implement_GPS_service_sets()
    {
        using var sp = Build();
        var registered = sp.GetRequiredService<AgOpenWeb.Services.Implement.ImplementSectionHeading>();
        Assert.Multiple(() =>
        {
            Assert.That(sp.GetRequiredService<AgOpenWeb.Services.Pipeline.ControlTick>().ImplementHeading, Is.SameAs(registered),
                "the tick's");
            Assert.That(sp.GetRequiredService<AgOpenWeb.Services.Implement.ImplementGpsService>().SectionHeading,
                Is.SameAs(registered), "the service's");
        });
    }

    /// <summary>SureTrack's rows are recorded where the sections are placed: by the same turn, from the container.</summary>
    [Test]
    public void SureTracks_rows_are_recorded_by_the_turn_the_sections_are_placed_by()
    {
        using var sp = Build();
        var source = (AgOpenWeb.Services.Track.ToolPositionImplementPoseSource)sp.GetRequiredService<IImplementPoseSource>();
        Assert.That(source.ImplementHeading, Is.SameAs(sp.GetRequiredService<AgOpenWeb.Services.Implement.ImplementSectionHeading>()));
        Assert.That(sp.GetRequiredService<AgOpenWeb.Services.Track.JobStripsService>(), Is.Not.Null, "and kept by job");
    }

    /// <summary>Fork: the listener for the radio's corrections is in the container; left out, the distance to a radio base
    /// would be a dash with nothing said.</summary>
    [Test]
    public void The_radio_corrections_service_is_registered()
    {
        using var sp = Build();
        Assert.That(sp.GetRequiredService<AgOpenWeb.Services.Gps.RadioCorrectionsService>().IsListening, Is.False);
    }

    /// <summary>
    /// Fork: Fork Extras › U-turns by the search planner is read from the settings when the pipeline is made, so the
    /// pipeline (and the Fork Extras service, for the Hello frame's old-method bit) get the planner only with it on then.
    /// </summary>
    [TestCase(true, TestName = "The pipeline is made with the U-turn planner, as by default")]
    [TestCase(false, TestName = "The pipeline is made with no U-turn planner, switched off in the saved settings")]
    public void The_pipeline_gets_the_U_turn_planner_only_with_its_extra_on_when_it_is_made(bool extraOn)
    {
        string? featuresBefore = Environment.GetEnvironmentVariable(AgOpenWeb.Models.FeatureSwitches.EnvironmentVariable);
        var enabledBefore = AgOpenWeb.Models.FeatureSwitches.Enabled;
        Environment.SetEnvironmentVariable(AgOpenWeb.Models.FeatureSwitches.EnvironmentVariable, null);
        try
        {
            using var sp = Build();
            sp.GetRequiredService<ISettingsService>().Load();
            sp.GetRequiredService<IConfigurationService>().LoadAppSettings();
            var store = sp.GetRequiredService<ConfigurationStore>();
            if (!extraOn) store.ForkExtras.Off |= AgOpenWeb.Models.ForkExtra.UTurnPlanner; // as the settings file had it
            WebBackend.WireCrossServices(sp);

            var pipeline = sp.GetRequiredService<IGpsPipelineService>();
            var link = pipeline.GetType().GetProperty("PlannerLink",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(pipeline);
            store.ForkExtras.Off ^= AgOpenWeb.Models.ForkExtra.UTurnPlanner; // switched after: the next start's

            // The Fork Extras service the container makes, started on the host loop as the backend starts it: the
            // Hello frame's old-method bit is the pipeline's planner, not the choice switched since.
            var extras = sp.GetRequiredService<AgOpenWeb.Services.Extras.ForkExtrasService>();
            bool helloPlanner = false;
            Assert.That(sp.GetRequiredService<IUiDispatcher>().InvokeAsync(() =>
            {
                extras.Start();
                helloPlanner = AgOpenWeb.Models.FeatureSwitches.UTurnPlanner;
                extras.Stop();
            }).Wait(TimeSpan.FromSeconds(10)), Is.True, "the host loop ran the start");
            Assert.Multiple(() =>
            {
                Assert.That(link is not null, Is.EqualTo(extraOn), "the pipeline plans with the planner");
                Assert.That(sp.GetService<AgOpenWeb.Services.YouTurn.TurnPlannerService>() is not null, Is.EqualTo(extraOn),
                    "the one given to the Fork Extras service, for the Hello frame");
                Assert.That(helloPlanner, Is.EqualTo(extraOn), "the Hello frame's old-method bit says what the pipeline runs");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgOpenWeb.Models.FeatureSwitches.EnvironmentVariable, featuresBefore);
            AgOpenWeb.Models.FeatureSwitches.Enabled = enabledBefore;
        }
    }

    // #1098: the reporter hears only what the store refuses after it is made. StartAsync has to
    // make it before appsettings.json is read; made later (WireCrossServices), the bad values are
    // still kept out, but neither the log nor the operator is told.
    [Test]
    public void A_bad_value_in_appsettings_json_is_told_to_the_first_screen()
    {
        // The start ends at the persistent state, the step after the settings: no port is opened.
        var persistent = Substitute.For<IPersistentStateService>();
        persistent.Load().Returns(_ => throw new StartEndsHere());
        using var sp = Build(services => services.AddSingleton(persistent));
        string file = sp.GetRequiredService<ISettingsService>().GetSettingsFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "nightStartHour": 99, "dayStartHour": 5 }""");

        Assert.ThrowsAsync<StartEndsHere>(() => WebBackend.StartAsync(sp, Substitute.For<IBoundaryImageryCapture>()));

        var display = sp.GetRequiredService<ConfigurationStore>().Display;
        Assert.That(display.DayStartHour, Is.EqualTo(5), "the file was read");
        Assert.That(display.NightStartHour, Is.EqualTo(new ConfigurationStore().Display.NightStartHour), "the bad value is kept out");

        var told = new List<string>();
        sp.GetRequiredService<SettingRefusalReporter>().Tell(told.Add); // as the web server does, once it is up
        Assert.That(told, Has.Count.EqualTo(1), "one notice for the file");
        Assert.That(told[0], Does.Contain("appsettings.json").And.Contain("Night starts").And.Contain("99"));
    }

    private sealed class StartEndsHere : Exception;
}
