// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>No work without the implement's receiver (T, 30 Dec 2026): with Implement GPS on and its position not usable,
/// AutoSteer and the sections go off and stay off until it is back or the operator chooses the tractor only.</summary>
[TestFixture, NonParallelizable]
public class ImplementReceiverHoldTests
{
    private static readonly ImplementReceiverLook Bad = new(true, false, 0, "the implement's receiver is not RTK fixed", true);
    private static readonly ImplementReceiverLook Good = new(true, true, 0, null, true);
    private static readonly ImplementReceiverLook NotUsed = new(false, false, 0, null, true);

    private ImplementReceiverLook _look;
    private ConfigurationStore _store = null!;
    private IConfigurationService _saves = null!;
    private MainViewModelBuilder _b = null!;
    private MainViewModel _vm = null!;
    private ImplementReceiverHold _hold = null!;
    private SectionControlState[] _sections = null!;
    private List<string> _told = null!;

    [SetUp]
    public void SetUp()
    {
        _look = Good;
        _store = new ConfigurationStore();
        _store.Connections.ImplementGpsEnabled = true;
        _saves = Substitute.For<IConfigurationService>();
        _b = new MainViewModelBuilder();
        _sections = new[] { new SectionControlState { Index = 0, ButtonState = SectionButtonState.Off },
            new SectionControlState { Index = 1, ButtonState = SectionButtonState.Off } };
        _b.SectionControlService.NumSections.Returns(2);
        _b.SectionControlService.SectionStates.Returns(_sections);
        _b.SectionControlService.When(s => s.SetAllSections(Arg.Any<SectionButtonState>())).Do(c =>
            _sections = _sections.Select(x => new SectionControlState { Index = x.Index, ButtonState = c.Arg<SectionButtonState>() }).ToArray());
        _b.SectionControlService.SectionStates.Returns(_ => _sections);
        _vm = _b.Build();
        _vm.IsFieldOpen = true;
        _vm.IsAutoSteerAvailable = true;
        _hold = new ImplementReceiverHold(() => _look, _store, _saves, new InlineUiDispatcher(),
            new RecordingTimerFactory(new List<ManualUiTimer>()), NullLogger<ImplementReceiverHold>.Instance);
        WebBackend.JoinReceiverHold(_hold, _vm, _b.SectionControlService);
        _told = new List<string>();
        _hold.Notice += _told.Add;
    }

    private void At(double seconds) => _hold.Look((long)((1000 + seconds) * Stopwatch.Frequency));
    private void SectionByHand() => _sections[1] = new SectionControlState { Index = 1, ButtonState = SectionButtonState.On };
    private bool AnySectionOn => _sections.Any(s => s.ButtonState != SectionButtonState.Off);

    private void Work()
    {
        if (!_vm.IsAutoSteerEngaged) _vm.ToggleAutoSteerCommand!.Execute(null);
        _vm.IsSectionMasterOn = true;
        SectionByHand();
        Assert.That(_vm.IsAutoSteerEngaged, Is.True);
    }

    private void AssertStopped(string why) => Assert.Multiple(() =>
    {
        Assert.That(_vm.IsAutoSteerEngaged, Is.False, why);
        Assert.That(_vm.IsSectionMasterOn, Is.False, why);
        Assert.That(AnySectionOn, Is.False, why);
    });

    [Test]
    public void A_bad_receiver_stops_the_work_and_stops_it_again_when_it_is_switched_on()
    {
        Work();
        At(0);
        Assert.That(_vm.IsAutoSteerEngaged, Is.True, "a good receiver changes nothing");
        _look = Bad;
        At(1);
        AssertStopped("the receiver lost its fix");
        Assert.That(_hold.Problem, Is.EqualTo(Bad.Problem));
        Assert.That(_told, Has.Count.EqualTo(1));

        for (int i = 0; i < 3; i++) { Work(); At(5 + i * 0.1); AssertStopped("switched on while held"); }
        Assert.That(_told, Has.Count.EqualTo(2), "told once for a burst of presses, not at each");
    }

    [Test]
    public void It_may_go_on_only_once_the_receiver_is_good_for_three_seconds_and_nothing_comes_back_by_itself()
    {
        Work();
        _look = Bad; At(0);
        _look = Good; At(1); At(3.5);
        Assert.That(_hold.Problem, Is.Not.Null, "good for 2.5 s");
        _look = Bad; At(3.6);
        _look = Good; At(4); At(6.5);
        Assert.That(_hold.Problem, Is.Not.Null, "a break starts the 3 s again");
        At(7.1);
        Assert.That(_hold.Problem, Is.Null);
        AssertStopped("the operator starts the work again, not the app");
        Work(); At(8);
        Assert.That(_vm.IsAutoSteerEngaged, Is.True);
    }

    [Test]
    public void Tractor_only_is_the_operators_choice_saved_and_frees_the_work_at_once()
    {
        _look = Bad; At(0);
        _hold.UseTractorOnly();
        Assert.Multiple(() =>
        {
            Assert.That(_store.Connections.ImplementGpsEnabled, Is.False);
            Assert.That(_hold.Problem, Is.Null);
            Assert.That(_told.Last(), Does.Contain("tractor only"));
        });
        _saves.Received(1).SaveAppSettings();
        _look = NotUsed;
        Work(); At(1);
        Assert.That(_vm.IsAutoSteerEngaged, Is.True);
    }

    [Test]
    public void A_press_that_comes_when_nothing_is_held_changes_nothing()
    {
        At(0);
        _hold.UseTractorOnly();
        Assert.That(_store.Connections.ImplementGpsEnabled, Is.True);
        _saves.DidNotReceive().SaveAppSettings();
    }

    [Test]
    public void Implement_GPS_switched_off_in_Network_IO_frees_the_work_too_and_off_from_the_start_never_holds_it()
    {
        _look = Bad; At(0);
        _look = NotUsed; At(0.1);
        Assert.That(_hold.Problem, Is.Null);
        Work(); At(0.2);
        Assert.That(_vm.IsAutoSteerEngaged, Is.True);
    }

    [Test]
    public void Free_Drive_is_left_alone_and_with_nothing_on_nothing_is_said()
    {
        _b.AutoSteerService.IsInFreeDriveMode.Returns(true);
        _look = Bad; At(0);
        _b.AutoSteerService.DidNotReceive().DisableFreeDrive();
        Assert.That(_told, Is.Empty, "nothing was on");
    }

    [Test]
    public void A_stop_that_fails_is_tried_again()
    {
        Work();
        var turnOff = _hold.TurnOff!;
        _hold.TurnOff = _ => throw new InvalidOperationException("a step that fails");
        _look = Bad;
        Assert.DoesNotThrow(() => At(0));
        _hold.TurnOff = turnOff;
        At(0.1);
        AssertStopped("the next look");
    }
}
