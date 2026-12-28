// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Reflection;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Implement;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The WORK input of the implement's own GPS board in the place of the tractor module's work switch (fork only;
/// Network IO › Implement GPS › <i>Its WORK input is the work switch</i>, off by default). A tester's trailed drill:
/// a sensor on it closes the input with the wheels off the ground, in work, and the sections go on and off with it,
/// as Tool › Switches › Work switch is set. The board's sentences are given to the app's own service
/// (<see cref="ImplementGpsService"/>, the one the view model is built with), and the switches are looked at as each
/// tractor fix does (<c>UpdateModuleSwitches</c>).
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore singleton, the data folder, UDP 9990.
public class ImplementWorkSwitchTests
{
    private MainViewModelBuilder _b = null!;
    private MainViewModel _vm = null!;
    private string _dataRoot = null!;
    private string? _dataRootBefore;
    private int _time = 101500;   // hhmmss of the next sentence: each one a new fix

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-implwork-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot);   // the day's file: not in the developer's own folder
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _b = new MainViewModelBuilder { ModuleCommunicationService = new ModuleCommunicationService(ConfigurationStore.Instance) };
        _vm = _b.Build();
        _vm.IsFieldOpen = true;   // the section buttons belong to a field
        TractorSwitch(closed: false);

        var tool = ConfigurationStore.Instance.Tool;
        tool.IsWorkSwitchEnabled = true;
        tool.IsWorkSwitchActiveLow = true;   // closed to ground = in work
        var c = ConfigurationStore.Instance.Connections;
        c.ImplementGpsEnabled = true;
        c.ImplementGpsWorkSwitch = true;
        StatusTick();                        // the listener starts
    }

    [TearDown]
    public void TearDown()
    {
        ConfigurationStore.Instance.Connections.ImplementGpsEnabled = false;
        StatusTick();                        // the port and the file closed
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch (IOException) { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private void Call(string method) =>
        typeof(MainViewModel).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_vm, null);

    // the service's 5 Hz tick: the listener opened or closed with the setting, what was heard taken
    private void StatusTick() => _b.ImplementGps.StatusTick();

    // each tractor fix looks at the switches
    private void Switches() => Call("UpdateModuleSwitches");

    // the tractor module's own work switch (PGN 253)
    private void TractorSwitch(bool closed) =>
        _b.AutoSteerService.LastSteerData.Returns(new SteerModuleData(
            ActualSteerAngle: 0, ImuHeading: 0, ImuRoll: 0, WorkSwitchActive: closed,
            SteerSwitchActive: true, RemoteButtonPressed: false, VwasFusionActive: false, PwmDisplay: 0));

    // one sentence from the implement's board, ending with its WORK input ("W1", "W0", or nothing: an older firmware),
    // heard agoMs ago; position false: its receiver sees no satellites, the sentence has no position in it
    // position false: the board's sentence with none, from a receiver with no sky since it started (no time on it
    // either), or with timed true from one that had the sky and lost it (its time still on it)
    private void Heard(string? work, long agoMs = 0, bool position = true, bool timed = false)
    {
        string body = (position
            ? string.Create(CultureInfo.InvariantCulture,
                $"PAOGI,{_time++}.00,3907.2345678,N,00851.6789012,W,4,30,0.5,85.1,0.8,3.9,271.35,-1.72,0.4,0")
            : timed
                ? string.Create(CultureInfo.InvariantCulture, $"PAOGI,{_time++}.00,,N,,W,0,00,99.99,,,,,,,0")
                : "PAOGI,,,,,,0,00,99.99,,,,,,,0") + (work == null ? "" : "," + work);
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        _b.ImplementGps.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
            Environment.TickCount64 - agoMs);
        StatusTick();
        Switches();
    }

    [Test]
    public void The_sections_go_on_with_the_input_closed_and_off_when_it_opens()
    {
        Heard("W0");
        Assert.That(_vm.IsSectionMasterOn, Is.False, "lifted: nothing on");

        Heard("W1");   // the drill goes into the ground
        Assert.That(_vm.IsSectionMasterOn, Is.True, "in work: the Auto sections on");
        Assert.That(_b.ImplementGps.View.WorkInput, Is.EqualTo(ImplementWorkInput.Closed));
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.InWork));

        Heard("W1");
        Assert.That(_vm.IsSectionMasterOn, Is.True, "it acts on a change only: still on");

        Heard("W0");   // lifted at the headland
        Assert.That(_vm.IsSectionMasterOn, Is.False, "lifted: off");
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.NotInWork));
    }

    [Test]
    public void The_operator_can_turn_the_sections_on_by_hand_while_it_says_lifted()
    {
        Heard("W0");
        _vm.ToggleSectionMasterCommand!.Execute(null);
        Heard("W0");
        Heard("W0");
        Assert.That(_vm.IsSectionMasterOn, Is.True, "the switch acts when it changes, not all the time: the button stays the operator's");
    }

    [Test]
    public void The_tractor_modules_work_switch_is_not_used_while_the_option_is_on()
    {
        Heard("W0");
        TractorSwitch(closed: true);         // something wired to the tractor module's own input closes it
        Heard("W0");
        Assert.That(_vm.IsSectionMasterOn, Is.False, "the tractor module's switch closed, the implement lifted: off");
    }

    [Test]
    public void With_the_option_off_the_tractor_modules_work_switch_is_the_one()
    {
        ConfigurationStore.Instance.Connections.ImplementGpsWorkSwitch = false;
        Heard("W0");
        Heard("W1");
        Assert.That(_vm.IsSectionMasterOn, Is.False, "the implement's input is shown and written, and switches nothing");
        Assert.That(_b.ImplementGps.View.WorkInput, Is.EqualTo(ImplementWorkInput.Closed));
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.Off));

        TractorSwitch(closed: true);
        Switches();
        Assert.That(_vm.IsSectionMasterOn, Is.True, "as before: the tractor module's switch");
    }

    [Test]
    public void With_Implement_GPS_switched_off_the_tractor_modules_work_switch_is_the_one()
    {
        ConfigurationStore.Instance.Connections.ImplementGpsEnabled = false;   // the option is hidden with it: not in force
        StatusTick();
        Switches();                          // the tractor module's switch open
        TractorSwitch(closed: true);
        Switches();
        Assert.That(_vm.IsSectionMasterOn, Is.True);
    }

    [Test]
    public void A_board_gone_silent_in_work_reads_as_lifted_and_the_operator_is_told_once()
    {
        var told = new List<string>();
        _vm.FailureReported += told.Add;
        Heard("W0");
        Heard("W1");
        Assume.That(_vm.IsSectionMasterOn, Is.True);

        // its last position is 3 s old (its power or its cable gone)
        Heard("W1", agoMs: ImplementWorkSwitch.SilentMs + 1000);
        Assert.That(_vm.IsSectionMasterOn, Is.False, "not known is never in work: the sections go off");
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.NotKnown));
        Assert.That(told, Has.Count.EqualTo(1));
        Assert.That(told[0], Does.StartWith("Implement GPS: its WORK input is no longer heard and reads as not in work"));

        Switches();
        Switches();
        Assert.That(told, Has.Count.EqualTo(1), "told once, not at every fix");

        Heard("W1");   // heard again, in work
        Assert.That(_vm.IsSectionMasterOn, Is.True, "back in work by itself");
    }

    [Test]
    public void The_option_taken_off_and_put_on_again_before_the_board_is_heard_is_not_told_as_a_loss()
    {
        var told = new List<string>();
        _vm.FailureReported += told.Add;
        Heard("W0");
        Heard("W1");
        Assume.That(_vm.IsSectionMasterOn, Is.True);

        var c = ConfigurationStore.Instance.Connections;
        c.ImplementGpsWorkSwitch = false;   // the operator takes the option off...
        StatusTick();
        Switches();
        Heard("W1", agoMs: ImplementWorkSwitch.SilentMs + 1000);   // ...the board's last sentence is 3 s old...
        c.ImplementGpsWorkSwitch = true;    // ...and the option is put on again
        StatusTick();
        Switches();
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.NotKnown));
        Assert.That(told, Is.Empty, "the input was not the work switch when the board went: nothing was lost in work");

        // the same with Tool › Switches › Work switch taken off and on again
        Heard("W1");
        Assume.That(_vm.IsSectionMasterOn, Is.True);
        var tool = ConfigurationStore.Instance.Tool;
        tool.IsWorkSwitchEnabled = false;
        StatusTick();
        Switches();
        Heard("W1", agoMs: ImplementWorkSwitch.SilentMs + 1000);
        tool.IsWorkSwitchEnabled = true;
        StatusTick();
        Switches();
        Assert.That(told, Is.Empty);

        // while it is the work switch, a board gone silent in work is still told
        Heard("W1");
        Heard("W1", agoMs: ImplementWorkSwitch.SilentMs + 1000);
        Assert.That(told, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_board_whose_receiver_has_no_position_still_switches_the_sections()
    {
        // no antenna on the bench: the board's sentences come with no position in them
        Heard("W0", position: false);
        Assert.That(_b.ImplementGps.View.Heard, Is.False, "no position: nothing to draw");
        Assert.That(_b.ImplementGps.View.WorkInput, Is.EqualTo(ImplementWorkInput.Open), "and the input is read all the same");
        Heard("W1", position: false);
        Assert.That(_vm.IsSectionMasterOn, Is.True, "in work");
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.InWork));
        Heard("W0", position: false);
        Assert.That(_vm.IsSectionMasterOn, Is.False, "lifted");

        // in the field: in work with a position, then the implement's receiver loses the sky
        var told = new List<string>();
        _vm.FailureReported += told.Add;
        Heard("W1");
        Assume.That(_vm.IsSectionMasterOn, Is.True);
        Heard("W1", position: false, timed: true);
        Heard("W1", position: false, timed: true);
        Assert.That(_vm.IsSectionMasterOn, Is.True, "the sections are placed by the tractor's GPS: they stay with the input");
        Assert.That(told, Is.Empty, "the board is heard: nothing to tell");
        Heard("W0", position: false, timed: true);
        Assert.That(_vm.IsSectionMasterOn, Is.False, "lifted at the headland, still with no position");
    }

    [Test]
    public void A_firmware_that_does_not_send_the_input_is_never_in_work_whatever_the_switch_setting()
    {
        Heard("W0");
        Heard(null);
        Assert.That(_vm.IsSectionMasterOn, Is.False);
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.NotKnown));

        // Active high (open): an input that is not known must not read as "open = in work"
        ConfigurationStore.Instance.Tool.IsWorkSwitchActiveLow = false;
        Heard(null);
        Assert.That(_vm.IsSectionMasterOn, Is.False, "not known is not open");
        Heard("W0");
        Assert.That(_vm.IsSectionMasterOn, Is.True, "Active high: the input open is in work");
        Heard("W1");
        Assert.That(_vm.IsSectionMasterOn, Is.False);
    }

    [Test]
    public void With_the_tools_work_switch_off_nothing_follows_the_input_and_the_card_says_so()
    {
        ConfigurationStore.Instance.Tool.IsWorkSwitchEnabled = false;
        Heard("W0");
        Heard("W1");
        Assert.That(_vm.IsSectionMasterOn, Is.False);
        Assert.That(_b.ImplementGps.View.WorkUse, Is.EqualTo(ImplementWorkUse.ToolSwitchOff));
    }
}
