// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.HandTests;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.HandTests;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.ViewModels;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The hand tests' setup runner (<see cref="HandTestSetupRunner"/>, Docs/HAND_TESTS.md) on a view model, its profiles
/// stood in: it loads a test's profiles and puts them back only while nothing steers and the tractor stands, and the
/// profiles a test left when the app stopped during it are offered back on the same rule. Sourcery on fork #406: the
/// rule was held by looking for the property's name in the code, so a guard turned round would have passed. Fork only.
/// </summary>
public class HandTestSetupHoldTests
{
    private string _folder = "";
    private MainViewModel _vm = null!;
    private ConfigurationStore _store = null!;
    private IConfigurationService _config = null!;
    private IAutoSteerService _autoSteer = null!;
    private readonly List<string> _toasts = new();

    private const string Pack = """
        { "format": "agopenweb-hand-tests", "version": 2, "name": "Pack",
          "tests": [ { "id": 9, "title": "Ditch", "steps": [ { "do": "Drive" } ], "setup": { "vehicle": "Puma" } } ] }
        """;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _store = ConfigurationStore.Instance;
        _store.ActiveVehicleProfileName = "Maxxum";
        _store.ActiveToolProfileName = "Drill";
        _folder = Path.Combine(Path.GetTempPath(), "aow-htsetup-" + Guid.NewGuid().ToString("N"));
        _toasts.Clear();
        var b = new MainViewModelBuilder();
        _config = b.ConfigurationService;
        _config.GetAvailableProfiles().Returns(new List<string> { "Maxxum", "Puma" });
        _config.GetAvailableToolProfiles().Returns(new List<string> { "Drill" });
        _config.LoadProfiles(Arg.Any<string>(), Arg.Any<string>()).Returns(c =>
        {
            _store.ActiveVehicleProfileName = c.ArgAt<string>(0);
            _store.ActiveToolProfileName = c.ArgAt<string>(1);
            return true;
        });
        _autoSteer = b.AutoSteerService;
        _vm = b.Build();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private (HandTestService Tests, HandTestSetupRunner Runner) New()
    {
        var tests = new HandTestService(new InlineUiDispatcher(), null, _folder);
        tests.ReadFolder();
        var runner = new HandTestSetupRunner(tests, _vm, _store, _config, Substitute.For<AgOpenWeb.Services.IFieldService>(),
            () => _folder, _ => { }, _toasts.Add, Substitute.For<IUiTimerFactory>(), Substitute.For<IGpsSimulationService>(),
            _autoSteer, Substitute.For<IJobService>(), (_, _, _) => { });
        return (tests, runner);
    }

    private static HandTestService Prepared(HandTestService tests, HandTestSetupRunner runner)
    {
        if (tests.Pack is null) Assert.That(tests.Load(Pack), Is.Null);
        Assert.That(tests.Begin(9), Is.Null);
        runner.Prepare();
        return tests;
    }

    [Test]
    public void With_nothing_steering_and_the_tractor_standing_the_setup_loads_the_tests_profiles_and_puts_them_back()
    {
        var (tests, runner) = New();
        Prepared(tests, runner);
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Ready), tests.Running.SetupNote);
        _config.Received(1).LoadProfiles("Puma", "Drill");

        tests.Stop();
        _config.Received(1).LoadProfiles("Maxxum", "Drill");
        Assert.That(_toasts, Has.Some.EqualTo("Profiles put back: Maxxum and Drill"));
    }

    [Test]
    public void Profiles_loaded_before_the_operator_takes_the_setup_over_are_still_put_back()
    {
        // Sourcery on fork #406: the pair was kept by the runner until the setup was done, so "I'll Set It Up" (or Stop
        // Test) while the field opened lost it.
        var (tests, runner) = New();
        Assert.That(tests.Load(Pack.Replace("\"vehicle\": \"Puma\"", "\"vehicle\": \"Puma\", \"field\": \"Farm\"")), Is.Null);
        Assert.That(tests.Begin(9), Is.Null);
        runner.Prepare();
        Assume.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Preparing), "waiting for the field to open");
        _config.Received(1).LoadProfiles("Puma", "Drill");

        runner.Cancel();          // "I'll Set It Up", as the web command does
        tests.SetupByHand();
        Assert.That((tests.Running!.RestoreVehicle, tests.Running.RestoreTool), Is.EqualTo(("Maxxum", "Drill")));
        tests.Stop();
        _config.Received(1).LoadProfiles("Maxxum", "Drill");
    }

    [Test]
    public void With_AutoSteer_on_the_setup_changes_nothing()
    {
        _vm.IsAutoSteerEngaged = true;
        var (tests, runner) = New();
        Prepared(tests, runner);
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Failed));
        Assert.That(tests.Running.SetupNote, Does.StartWith("Turn AutoSteer off first"));
        _config.DidNotReceive().LoadProfiles(Arg.Any<string>(), Arg.Any<string>());
        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Maxxum"));
    }

    [Test]
    public void With_Free_Drive_on_the_setup_changes_nothing()
    {
        _autoSteer.IsInFreeDriveMode.Returns(true);
        var (tests, runner) = New();
        Prepared(tests, runner);
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Failed));
        Assert.That(tests.Running.SetupNote, Does.StartWith("Turn Free Drive, Bench and the steer wizard off first"));
        _config.DidNotReceive().LoadProfiles(Arg.Any<string>(), Arg.Any<string>());
    }

    [Test]
    public void A_test_ended_while_AutoSteer_is_on_leaves_the_profiles_and_says_so()
    {
        var (tests, runner) = New();
        Prepared(tests, runner);
        _vm.IsAutoSteerEngaged = true;
        tests.Stop();
        _config.DidNotReceive().LoadProfiles("Maxxum", "Drill");
        Assert.That(_toasts, Has.Some.EqualTo("Profiles not put back while AutoSteer is on: load Maxxum and Drill yourself"));
    }

    [Test]
    public void Profiles_left_by_a_test_the_app_stopped_during_are_put_back_only_with_nothing_steering()
    {
        var (tests, runner) = New();
        Prepared(tests, runner);
        Assume.That(_store.ActiveVehicleProfileName, Is.EqualTo("Puma"));

        var (again, runnerAgain) = New();   // the app stopped during test 9 and started again
        Assert.That(again.Stranded, Is.EqualTo(new HandTestPutBack(9, "Ditch", "Maxxum", "Drill")));

        _autoSteer.IsInFreeDriveMode.Returns(true);
        runnerAgain.PutBackStranded();
        _config.DidNotReceive().LoadProfiles("Maxxum", "Drill");
        Assert.That(_toasts[^1], Does.StartWith("Profiles not put back while the app drives the steering"));
        Assert.That(again.Stranded, Is.Not.Null);

        _autoSteer.IsInFreeDriveMode.Returns(false);
        runnerAgain.PutBackStranded();
        _config.Received(1).LoadProfiles("Maxxum", "Drill");
        Assert.That(again.Stranded, Is.Null);
        Assert.That(File.Exists(Path.Combine(_folder, HandTestService.PutBackFile)), Is.False);
    }
}
