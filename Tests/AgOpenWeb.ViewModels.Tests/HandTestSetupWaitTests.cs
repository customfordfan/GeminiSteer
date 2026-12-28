// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using AgOpenWeb.Models;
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
/// The hand tests' setup runner (<see cref="HandTestSetupRunner"/>, Docs/HAND_TESTS.md) driven through a field's open:
/// nothing of the test is set while the open is under way (the busy overlay) or not yet announced, the hold is asked
/// again once it is (AutoSteer put on during the wait), and the U-turn skip it set is not put back once it is kept per
/// field. Sourcery on fork #488: these were held by looking for names in the code only. Fork only.
/// </summary>
public class HandTestSetupWaitTests
{
    private string _folder = "";
    private MainViewModel _vm = null!;
    private ConfigurationStore _store = null!;
    private IGpsSimulationService _sim = null!;
    private IUiTimer _timer = null!;
    private readonly List<string> _opened = new();
    private readonly List<string> _toasts = new();

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _store = ConfigurationStore.Instance;
        _folder = Path.Combine(Path.GetTempPath(), "aow-htwait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _opened.Clear();
        _toasts.Clear();
        _vm = new MainViewModelBuilder().Build();
        _sim = Substitute.For<IGpsSimulationService>();
        _timer = Substitute.For<IUiTimer>();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private static string PackWith(string setup) => """
        { "format": "agopenweb-hand-tests", "version": 2, "name": "Pack",
          "tests": [ { "id": 9, "title": "Ditch", "steps": [ { "do": "Drive" } ], "setup": { SETUP } } ] }
        """.Replace("SETUP", setup);

    private HandTestService Begin(string setup, out HandTestSetupRunner runner)
    {
        var tests = new HandTestService(new InlineUiDispatcher(), null, _folder);
        tests.ReadFolder();
        var timers = Substitute.For<IUiTimerFactory>();
        timers.Create().Returns(_timer);
        runner = new HandTestSetupRunner(tests, _vm, _store, Substitute.For<IConfigurationService>(),
            Substitute.For<AgOpenWeb.Services.IFieldService>(), () => _folder, _opened.Add, _toasts.Add, timers, _sim,
            Substitute.For<IAutoSteerService>(), Substitute.For<IJobService>(), (_, _, _) => { });
        Assert.That(tests.Load(PackWith(setup)), Is.Null);
        Assert.That(tests.Begin(9), Is.Null);
        return tests;
    }

    // The field's open ends by announcing it (MainViewModel's OpenAnnounce step); raised here as that step raises it.
    private void Announce(Field field)
    {
        var raise = (Action<Field?>?)typeof(MainViewModel)
            .GetField(nameof(MainViewModel.FieldFullyLoaded), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_vm);
        raise?.Invoke(field);
    }

    private void Tick() => _timer.Tick += Raise.Event();

    [Test]
    public void Nothing_is_set_while_the_field_is_still_opening_or_not_yet_announced()
    {
        _vm.IsSimulatorEnabled = true;
        var tests = Begin("\"needs\": [\"simulator\"], \"field\": \"Farm\", \"start\": [10, 20, 90]", out var runner);
        runner.Prepare();
        Assert.That(_opened, Is.EqualTo(new[] { "Farm" }));
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Preparing));

        // Open, the busy overlay still up: its steps would move the simulator after the test had.
        var farm = new Field { Name = "Farm" };
        _vm.ActiveField = farm;
        _vm.State.UI.IsBusy = true;
        Tick();
        // The overlay gone, the open not yet announced: its last steps are still to run.
        _vm.State.UI.IsBusy = false;
        Tick();
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Preparing));
        _sim.DidNotReceive().SetHeading(Arg.Any<double>());

        Announce(farm);
        Tick();
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Ready), tests.Running.SetupNote);
        _sim.Received(1).SetHeading(Math.PI / 2);
    }

    [Test]
    public void AutoSteer_put_on_while_the_field_opens_refuses_the_start()
    {
        _vm.IsSimulatorEnabled = true;
        var tests = Begin("\"needs\": [\"simulator\"], \"field\": \"Farm\", \"start\": [10, 20, 90]", out var runner);
        runner.Prepare();
        var farm = new Field { Name = "Farm" };
        _vm.ActiveField = farm;
        Announce(farm);
        _vm.IsAutoSteerEngaged = true;
        Tick();
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Failed));
        Assert.That(tests.Running.SetupNote, Does.StartWith("Turn AutoSteer off first"));
        _sim.DidNotReceive().SetHeading(Arg.Any<double>());
    }

    [Test]
    public void A_setup_that_only_opens_a_field_is_not_prepared_with_AutoSteer_put_on_while_it_opened()
    {
        // Sourcery on fork #488: the hold was asked again only before a skip, track or start, so a test that only
        // opens a field was "prepared" with AutoSteer steering.
        var tests = Begin("\"field\": \"Farm\"", out var runner);
        runner.Prepare();
        var farm = new Field { Name = "Farm" };
        _vm.ActiveField = farm;
        Announce(farm);
        _vm.IsAutoSteerEngaged = true;
        Tick();
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Failed));
        Assert.That(tests.Running.SetupNote, Does.StartWith("Turn AutoSteer off first").And.Contain("field Farm open"));

        _vm.IsAutoSteerEngaged = false;
        runner.Prepare();   // Try Again: the field is open, nothing to wait for
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Ready), tests.Running.SetupNote);
    }

    // A test that sets the skip in its copy of the field, the copy already made for it and open.
    private HandTestService SkipSet(out HandTestSetupRunner runner)
    {
        const string setup = "\"field\": \"Farm\", \"copy\": \"Farm HT\", \"skip\": { \"mode\": \"alternative\", \"rows\": 2 }";
        var tests = Begin(setup, out runner);
        var copy = Directory.CreateDirectory(Path.Combine(_folder, "Farm HT")).FullName;
        File.WriteAllText(Path.Combine(copy, HandTestFieldCopy.MarkerFile), System.Text.Json.JsonSerializer.Serialize(
            new { madeFor = "AgOpenWeb hand tests", test = 9, drawing = HandTestFieldCopy.Drawing(tests.Pack!.Find(9)!.Setup!) }));
        _vm.ActiveField = new Field { Name = "Farm HT" };
        runner.Prepare();
        Assert.That(tests.Running!.Setup, Is.EqualTo(HandTestSetupStage.Ready), tests.Running.SetupNote);
        Assert.That((_vm.UTurnSkipMode, _vm.UTurnSkipRows), Is.EqualTo((1, 2)));
        return tests;
    }

    [Test]
    public void The_skip_a_test_set_is_put_back_when_it_is_not_kept_per_field()
    {
        _store.ForkExtras.Off |= ForkExtra.UTurnSkipPerField;
        var tests = SkipSet(out _);
        tests.Stop();
        Assert.That((_vm.UTurnSkipMode, _vm.UTurnSkipRows), Is.EqualTo((0, 0)));
    }

    [Test]
    public void The_skip_is_not_put_back_once_it_is_kept_per_field_and_the_operator_is_told()
    {
        // Sourcery on fork #488: switched to "kept per field" during the test, a tap to put it back would write it into
        // the open field's own file, which may be another field than the test's copy.
        _store.ForkExtras.Off |= ForkExtra.UTurnSkipPerField;
        var tests = SkipSet(out _);
        _store.ForkExtras.Off &= ~ForkExtra.UTurnSkipPerField;
        tests.Stop();
        Assert.That((_vm.UTurnSkipMode, _vm.UTurnSkipRows), Is.EqualTo((1, 2)));
        Assert.That(_toasts, Has.Some.StartsWith("U-turn skip not put back: it is kept per field now"));
    }

    [Test]
    public void The_skip_stays_in_the_copy_while_it_is_kept_per_field()
    {
        var tests = SkipSet(out _);   // kept per field by definition
        tests.Stop();
        Assert.That((_vm.UTurnSkipMode, _vm.UTurnSkipRows), Is.EqualTo((1, 2)));
        Assert.That(_toasts, Has.None.Contains("U-turn skip"));
    }

    [Test]
    public void The_skip_is_put_back_when_it_stops_being_kept_per_field_before_the_test_ends()
    {
        // Sourcery on fork #529: kept per field when the test set it and switched off before it ended, the test's skip
        // stayed in use and carried over to the next field.
        var tests = SkipSet(out _);   // kept per field by definition
        _store.ForkExtras.Off |= ForkExtra.UTurnSkipPerField;
        tests.Stop();
        Assert.That((_vm.UTurnSkipMode, _vm.UTurnSkipRows), Is.EqualTo((0, 0)));
    }
}
