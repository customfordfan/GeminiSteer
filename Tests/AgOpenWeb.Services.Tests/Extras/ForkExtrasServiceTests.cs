// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Extras;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Extras;

/// <summary>
/// The Fork Extras page's switches as a service (fork only): the page's command saves and logs the choice, and the
/// official switched features (web cards, AgShare, the virtual terminal) follow it, the terminal at the next start.
/// </summary>
[TestFixture, NonParallelizable] // FeatureSwitches.Enabled is the process's
public class ForkExtrasServiceTests
{
    private ConfigurationStore _config = null!;
    private IConfigurationService _configService = null!;
    private IGpsPipelineService _pipeline = null!;
    private LinesLogger _log = null!;
    private SwitchedFeature _enabledBefore;

    [SetUp]
    public void SetUp()
    {
        _enabledBefore = FeatureSwitches.Enabled;
        _config = new ConfigurationStore();
        _configService = Substitute.For<IConfigurationService>();
        _pipeline = Substitute.For<IGpsPipelineService>();
        _log = new LinesLogger();
    }

    [TearDown]
    public void TearDown() => FeatureSwitches.Enabled = _enabledBefore;

    private ForkExtrasService Service(IUiDispatcher? host = null, TurnPlannerService? planner = null) =>
        new(_config, _configService, host ?? new InlineUiDispatcher(), _pipeline, _log, planner);

    [Test]
    public void A_switch_from_the_page_is_saved_and_written_in_the_log()
    {
        var s = Service();
        s.Start();
        Assert.That(s.Set("rate|0", simulator10xOn: false), Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.IsOn(ForkExtra.RateBySectionsOn), Is.False);
            Assert.That(_log.Lines, Does.Contain("[Fork extras] Rate counts the sections on: off (as official)"));
        });
        _configService.Received(1).SaveAppSettings();

        s.Set("rate|1", simulator10xOn: false);
        Assert.That(_config.ForkExtras.Off, Is.EqualTo(ForkExtras.OffByDefault));
        Assert.That(_log.Lines, Does.Contain("[Fork extras] Rate counts the sections on: on"));
        _configService.Received(2).SaveAppSettings();
    }

    [Test]
    public void A_button_hidden_or_shown_on_the_Bar_Buttons_page_is_saved_and_written_in_the_log()
    {
        var s = Service();
        s.Start();
        s.SetButton("tramLines|1");
        s.SetButton("flags|1");
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.TramLines | BarButton.Flags));
            Assert.That(_log.Lines, Does.Contain("[Bar buttons] Hidden: Flags, Tram lines"));
        });
        _configService.Received(2).SaveAppSettings();

        s.SetButton("tramLines|0");
        Assert.That(_config.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.Flags));
        s.SetButton("all|0"); // Show All
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.None));
            Assert.That(_log.Lines, Does.Contain("[Bar buttons] Hidden: none"));
        });
        _configService.Received(4).SaveAppSettings();
    }

    [Test]
    public void A_quick_button_picked_or_taken_off_is_saved_and_written_in_the_log_and_a_sixth_is_refused()
    {
        var s = Service();
        s.Start();
        foreach (var key in new[] { "driveAB", "recordCurve", "boundaryCurve", "boundaryEdge", "tracks" })
            Assert.That(s.SetQuickButton(key + "|1"), Is.Null, key);
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.QuickButtons, Is.EqualTo(QuickButton.DriveAB | QuickButton.RecordCurve
                | QuickButton.BoundaryCurve | QuickButton.LongestEdge | QuickButton.Tracks));
            Assert.That(_log.Lines, Does.Contain("[Bar buttons] Quick buttons: Drive AB, Record a curve, Curve along the boundary, "
                + "AB line on the longest edge, Tracks"));
        });
        _configService.Received(5).SaveAppSettings();

        // A sixth: the bar shows five, so the operator is told and nothing changes.
        Assert.That(s.SetQuickButton("drawCurve|1"), Is.EqualTo("Up to 5 quick buttons: take one off first"));
        Assert.That(_config.ForkExtras.QuickButtons & QuickButton.DrawCurve, Is.EqualTo(QuickButton.None));
        _configService.Received(5).SaveAppSettings();

        Assert.That(s.SetQuickButton("recordCurve|0"), Is.Null);
        Assert.That(s.SetQuickButton("drawCurve|1"), Is.Null, "taken off one first, it fits");
        Assert.That(_config.ForkExtras.QuickButtons, Is.EqualTo(QuickButton.DriveAB | QuickButton.BoundaryCurve
            | QuickButton.LongestEdge | QuickButton.DrawCurve | QuickButton.Tracks));
        _configService.Received(7).SaveAppSettings();
    }

    [Test]
    public void A_quick_button_command_that_names_no_quick_button_or_says_nothing_new_changes_nothing()
    {
        // A+ is no quick button (its B is put by itself, and an installer's customers made crooked lines with it), and a
        // command sent twice (a double tap) or with a last field other than exactly 1 or 0 changes nothing.
        var s = Service();
        s.Start();
        s.SetQuickButton("driveAB|1");
        _configService.ClearReceivedCalls();
        _log.Lines.Clear();
        foreach (var arg in new[] { "aPlus|1", "allEdges|1", "driveAB|1", "recordCurve|x", "recordCurve|", "recordCurve|1|x",
                     "recordCurve", "|1", "tracks|00" })
            Assert.That(s.SetQuickButton(arg), Is.Null, arg);
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.QuickButtons, Is.EqualTo(QuickButton.DriveAB));
            Assert.That(_log.Lines, Is.Empty);
        });
        _configService.DidNotReceive().SaveAppSettings();
    }

    [Test]
    public void A_button_that_is_not_on_the_page_can_not_be_hidden()
    {
        // AutoSteer, the sections, the U-turn button and the app menu are not in BarButtons.All: the page has no row for
        // them, and a command naming them (an old page, a typing mistake) changes nothing.
        var s = Service();
        s.Start();
        foreach (var arg in new[] { "autoSteer|1", "sections|1", "uTurn|1", "fileMenu|1", "all|1", "tramLines", "flags|1|x" })
            s.SetButton(arg);
        Assert.That(_config.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.None));
        _configService.DidNotReceive().SaveAppSettings();
    }

    [Test]
    public void A_command_whose_last_field_is_not_exactly_1_or_0_changes_nothing()
    {
        // Read as "not 1", a malformed last field showed a hidden button, all of them with all|..., and switched an
        // extra off (Sourcery on #427).
        var s = Service();
        s.Start();
        s.SetButton("tramLines|1");
        _configService.ClearReceivedCalls();
        foreach (var arg in new[] { "tramLines|x", "tramLines|0|x", "tramLines|", "tramLines|00", "all|1|x", "all|", "all|x" })
            s.SetButton(arg);
        foreach (var arg in new[] { "rate|x", "rate|", "rate|0|x", "rate| 0" })
            s.Set(arg, simulator10xOn: false);
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.TramLines));
            Assert.That(_config.ForkExtras.Off, Is.EqualTo(ForkExtras.OffByDefault));
        });
        _configService.DidNotReceive().SaveAppSettings();
    }

    [Test]
    public void The_same_choice_again_or_a_key_no_extra_has_changes_nothing()
    {
        var s = Service();
        s.Start();
        s.Set("kmh|1", simulator10xOn: false);            // already on
        s.Set("nothing|0", simulator10xOn: false);        // no such extra
        s.Set("kmh", simulator10xOn: false);              // no state
        Assert.That(_config.ForkExtras.Off, Is.EqualTo(ForkExtras.OffByDefault));
        _configService.DidNotReceive().SaveAppSettings();
    }

    [Test]
    public void A_value_other_than_0_or_1_switches_nothing()
    {
        var s = Service();
        s.Start();
        s.Set("kmh|2", simulator10xOn: false);
        s.Set("kmh|", simulator10xOn: false);
        s.Set("kmh|off", simulator10xOn: false);
        s.Set("kmh|0|1", simulator10xOn: false);
        s.SetButton("tramLines|yes");
        s.SetButton("tramLines|");
        s.SetButton("all|1");
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.Off, Is.EqualTo(ForkExtras.OffByDefault));
            Assert.That(_config.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.None));
            Assert.That(_log.Lines, Is.Empty);
        });
        _configService.DidNotReceive().SaveAppSettings();
    }

    [Test]
    public void Web_cards_and_AgShare_follow_a_settings_reset_too()
    {
        var s = Service();
        s.Start();
        s.Set("webCards|0", simulator10xOn: false);
        s.Set("agShare|0", simulator10xOn: false);
        Assert.That(FeatureSwitches.WebCards || FeatureSwitches.AgShare, Is.False);

        // A settings reset or recovery loads the defaults into the store, not through the page's command.
        _config.ForkExtras.Off = ForkExtras.OffByDefault;
        Assert.That(FeatureSwitches.WebCards && FeatureSwitches.AgShare, Is.True,
            "the page shows them again, so the host takes their commands again");
        _config.ForkExtras.Off = ForkExtras.OffByDefault | ForkExtra.WebCards | ForkExtra.VirtualTerminal;
        Assert.Multiple(() =>
        {
            Assert.That(FeatureSwitches.WebCards, Is.False);
            Assert.That(FeatureSwitches.VirtualTerminal, Is.True, "the terminal changes only at the next start");
        });

        s.Stop();
        _config.ForkExtras.Off = ForkExtras.OffByDefault;
        Assert.That(FeatureSwitches.WebCards, Is.False, "a stopped backend no longer follows the store");
    }

    [Test]
    public void Web_cards_and_AgShare_follow_the_switch_at_once()
    {
        var s = Service();
        s.Start();
        Assert.That(FeatureSwitches.WebCards && FeatureSwitches.AgShare, Is.True, "the fork runs them by default");
        s.Set("webCards|0", simulator10xOn: false);
        s.Set("agShare|0", simulator10xOn: false);
        Assert.That(FeatureSwitches.WebCards || FeatureSwitches.AgShare, Is.False);
        Assert.That(FeatureSwitches.Allows("webcard.save", "", FeatureSwitches.Enabled), Is.False, "their commands refused");
        s.Set("webCards|1", simulator10xOn: false);
        Assert.That(FeatureSwitches.WebCards, Is.True);
    }

    [Test]
    public void The_virtual_terminal_changes_at_the_next_start_and_the_operator_is_told()
    {
        var s = Service();
        s.Start();
        Assert.That(s.Set("vt|0", simulator10xOn: false), Is.EqualTo("ISOBUS virtual terminal: off the next time AgOpenWeb starts"));
        Assert.That(FeatureSwitches.VirtualTerminal, Is.True, "it runs until the app starts again");
        Assert.That(s.Set("vt|1", simulator10xOn: false), Is.Null, "back to what runs: nothing to wait for");

        s.Set("vt|0", simulator10xOn: false);
        Service().Start(); // the next start, with the choice saved
        Assert.That(FeatureSwitches.VirtualTerminal, Is.False);
    }

    [Test]
    public void The_U_turn_planner_changes_at_the_next_start_and_the_Hello_bit_is_the_pipelines()
    {
        string? featuresBefore = Environment.GetEnvironmentVariable(FeatureSwitches.EnvironmentVariable);
        Environment.SetEnvironmentVariable(FeatureSwitches.EnvironmentVariable, null);
        try
        {
            // On by default (the fork follows the official app): the pipeline was made with the planner.
            using var planner = new TurnPlannerService(NullLogger<TurnPlannerService>.Instance);
            var s = Service(planner: planner);
            s.Start();
            Assert.That(_config.ForkExtras.IsOn(ForkExtra.UTurnPlanner), Is.True, "on by default");
            Assert.That(FeatureSwitches.UTurnPlanner, Is.True, "the Hello frame says the planner runs (no old-method bit)");
            Assert.That(s.Set("uTurnPlanner|0", simulator10xOn: false),
                Is.EqualTo("U-turns by the search planner: off the next time AgOpenWeb starts"));
            Assert.Multiple(() =>
            {
                Assert.That(_config.ForkExtras.IsOn(ForkExtra.UTurnPlanner), Is.False, "saved");
                Assert.That(FeatureSwitches.UTurnPlanner, Is.True, "the pipeline plans with it until the app starts again");
            });
            Assert.That(s.Set("uTurnPlanner|1", simulator10xOn: false), Is.Null, "back to what runs: nothing to wait for");

            // The next start: the pipeline was given no planner (BackendServices), so the Hello frame says the method
            // before it runs.
            s.Set("uTurnPlanner|0", simulator10xOn: false);
            s.Stop(); // this backend's end
            var next = Service();
            next.Start();
            Assert.That(FeatureSwitches.UTurnPlanner, Is.False);
            Assert.That(FeatureSwitches.Enabled & SwitchedFeature.OldUTurn, Is.EqualTo(SwitchedFeature.OldUTurn));
            _config.ForkExtras.Off |= ForkExtra.WebCards; // another extra switched: the old-method bit stays the pipeline's
            Assert.That(!FeatureSwitches.UTurnPlanner && !FeatureSwitches.WebCards, Is.True);
            Assert.That(next.Set("uTurnPlanner|1", simulator10xOn: false),
                Is.EqualTo("U-turns by the search planner: on the next time AgOpenWeb starts"));
            Assert.That(FeatureSwitches.UTurnPlanner, Is.False, "the method before it until the app starts again");

            // AGOPENWEB_FEATURES=oldturn on this computer keeps it off, whatever the page says.
            Environment.SetEnvironmentVariable(FeatureSwitches.EnvironmentVariable, "oldturn");
            next.Set("uTurnPlanner|0", simulator10xOn: false);
            Assert.That(next.Set("uTurnPlanner|1", simulator10xOn: false),
                Is.EqualTo("U-turns by the search planner: stays off, AGOPENWEB_FEATURES=oldturn is set on this computer"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(FeatureSwitches.EnvironmentVariable, featuresBefore);
        }
    }

    [Test]
    public void The_start_puts_the_saved_choice_in_force_afresh_and_logs_it()
    {
        FeatureSwitches.Enabled = SwitchedFeature.None; // the last backend's, in a process that outlives it
        _config.ForkExtras.Off = ForkExtra.AgShare | ForkExtra.KmPerHour | ForkExtras.OffByDefault;
        Service().Start();
        Assert.Multiple(() =>
        {
            // The pipeline was made with no planner here: the method before it, as the Hello frame then says.
            Assert.That(FeatureSwitches.Enabled,
                Is.EqualTo(SwitchedFeature.VirtualTerminal | SwitchedFeature.WebCards | SwitchedFeature.OldUTurn));
            Assert.That(_log.Lines, Does.Contain("[Fork extras] off: Speeds in km/h, AgShare"));
        });
    }

    [Test]
    public void The_diagnostics_line_is_off_until_switched_on_and_a_start_as_by_default_logs_nothing()
    {
        var s = Service();
        s.Start();
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.IsOn(ForkExtra.DiagnosticsLine), Is.False, "off, as official");
            Assert.That(_log.Lines, Is.Empty, "nothing switched away from its default");
        });

        Assert.That(s.Set("diagLine|1", simulator10xOn: false), Is.Null);
        Assert.That(_config.ForkExtras.IsOn(ForkExtra.DiagnosticsLine), Is.True);
        Assert.That(_log.Lines, Does.Contain("[Fork extras] Diagnostics line (FPS, LINK, CTRL): on"));
        _configService.Received(1).SaveAppSettings();

        Service().Start(); // the next start, with the choice saved
        Assert.That(_log.Lines, Does.Contain("[Fork extras] on: Diagnostics line (FPS, LINK, CTRL)"));
    }

    [Test]
    public void The_XTE_display_filter_is_off_until_switched_on_and_can_be_switched_with_AutoSteer_on()
    {
        // The page only: the light bar's number. Nothing steered changes, so AutoSteer on does not hold it back.
        var s = Service();
        s.Start();
        _pipeline.IsAutoSteerEngaged.Returns(true);
        Assert.Multiple(() =>
        {
            Assert.That(_config.ForkExtras.IsOn(ForkExtra.XteDisplayFilter), Is.False, "off, as official");
            Assert.That(s.Set("xteFilter|1", simulator10xOn: false), Is.Null);
            Assert.That(_config.ForkExtras.IsOn(ForkExtra.XteDisplayFilter), Is.True);
            Assert.That(_log.Lines, Does.Contain("[Fork extras] XTE display filter: on"));
        });
    }

    [Test]
    public void An_extra_that_changes_the_steering_is_switched_only_with_AutoSteer_off()
    {
        var s = Service();
        s.Start();
        _pipeline.IsAutoSteerEngaged.Returns(true);
        Assert.Multiple(() =>
        {
            Assert.That(s.Set("frontBends|0", simulator10xOn: false),
                Is.EqualTo("Switch AutoSteer off first: A front implement round bends changes the steering"));
            Assert.That(s.Set("sideStep|0", simulator10xOn: false), Does.StartWith("Switch AutoSteer off first"));
            Assert.That(_config.ForkExtras.Off, Is.EqualTo(ForkExtras.OffByDefault), "nothing changed");
            Assert.That(_log.Lines, Does.Contain("[Fork extras] A front implement round bends: not switched off, AutoSteer is on"));
            Assert.That(s.Set("rate|0", simulator10xOn: false), Is.Null, "an extra that does not steer is switched as before");
        });
        _configService.Received(1).SaveAppSettings();

        _pipeline.IsAutoSteerEngaged.Returns(false);
        Assert.That(s.Set("frontBends|0", simulator10xOn: false), Is.Null);
        Assert.That(_config.ForkExtras.IsOn(ForkExtra.FrontImplementBends), Is.False);
        _pipeline.IsAutoSteerEngaged.Returns(true);
        Assert.That(s.Set("frontBends|1", simulator10xOn: false), Does.StartWith("Switch AutoSteer off first"), "nor back on with AutoSteer on");
        Assert.That(_config.ForkExtras.IsOn(ForkExtra.FrontImplementBends), Is.False);
    }

    [Test]
    public void The_simulators_time_lapse_is_switched_only_with_its_10x_off()
    {
        var s = Service();
        s.Start();
        Assert.Multiple(() =>
        {
            Assert.That(s.Set("timeLapse|0", simulator10xOn: true),
                Is.EqualTo("Switch the simulator's 10x off first: The simulator's 10x is a time-lapse changes what it does"));
            Assert.That(_config.ForkExtras.Off, Is.EqualTo(ForkExtras.OffByDefault), "nothing changed");
            Assert.That(_log.Lines,
                Does.Contain("[Fork extras] The simulator's 10x is a time-lapse: not switched off, the simulator's 10x is on"));
            Assert.That(s.Set("uTurnSkipPerField|0", simulator10xOn: true), Is.Null, "another extra is switched as before");
        });

        Assert.That(s.Set("timeLapse|0", simulator10xOn: false), Is.Null);
        Assert.That(_config.ForkExtras.IsOn(ForkExtra.SimulatorTimeLapse), Is.False);
        Assert.That(s.Set("timeLapse|1", simulator10xOn: true), Does.StartWith("Switch the simulator's 10x off first"),
            "nor back on with the 10x on");
        Assert.That(_config.ForkExtras.IsOn(ForkExtra.SimulatorTimeLapse), Is.False);
    }

    [Test]
    public void A_choice_is_made_on_the_host_loop_only()
    {
        var elsewhere = Substitute.For<IUiDispatcher>();
        elsewhere.CheckAccess().Returns(false);
        var s = Service(elsewhere);
#if DEBUG
        Assert.Throws<InvalidOperationException>(() => s.Set("rate|0", simulator10xOn: false));
#else
        Assert.Pass("checked in debug builds only");
#endif
    }

    private sealed class LinesLogger : ILogger<ForkExtrasService>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}
