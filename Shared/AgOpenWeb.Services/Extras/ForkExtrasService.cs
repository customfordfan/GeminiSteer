// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Extras;

/// <summary>
/// The *Fork Extras* page's switches (fork only): an extra switched off on that page runs the official app's way at
/// its one door (<see cref="ForkExtras"/>). The page sends <c>extras.set|key|0</c> or <c>|1</c>; this saves the choice
/// in AppSettings (it is this computer's, not a machine's), writes it in the log, and passes the official switched
/// features (web cards, AgShare, the virtual terminal) on to <see cref="FeatureSwitches"/>, which the web server reads.
/// Each extra reads its own switch where it starts (the GPS cycle, the page): nothing else is held here. An extra that
/// changes the steering (<see cref="ForkExtraInfo.OnlyWithAutoSteerOff"/>) is switched only while AutoSteer is off: with
/// it on, the page's command is refused and the operator told why, so the line steered never changes under the tractor.
/// The simulator's time-lapse (<see cref="ForkExtraInfo.OnlyWithSimulator10xOff"/>) is switched only while the
/// simulator's 10x is off, the same way: the 10x in force is put in place when it is pressed. It also keeps the buttons
/// hidden from the map's bars on the *Bar Buttons* page (<see cref="SetButton"/>, <see cref="BarButtons"/>). The search
/// U-turn planner (<see cref="ForkExtra.UTurnPlanner"/>) is the one the GPS pipeline was given when it was made: it is
/// given to this service too (null with it off), and the Hello frame's old-method bit says when there is none
/// (<see cref="SwitchedFeature.OldUTurn"/>, as the official app sets it with <c>AGOPENWEB_FEATURES=oldturn</c>).
///
/// <para><b>Thread.</b> The host loop owns the choice (<see cref="ConfigurationStore.ForkExtras"/>, the buttons hidden
/// too): the page's command comes there from the web wiring and <see cref="Start"/> runs there, called by the backend
/// (<c>WebBackend.StartServices</c>); debug and test builds fail a write from another thread. The GPS cycle's worker
/// reads the choice whole (one 32-bit value), and the web server's threads read <see cref="FeatureSwitches.Enabled"/>,
/// which is set here and only replaced whole. It follows the store's choice however that changes (the page, a settings
/// reset or recovery loading the defaults: <see cref="OnStoreChanged"/>), from <see cref="Start"/> to <see cref="Stop"/>.</para>
/// </summary>
public sealed class ForkExtrasService
{
    private readonly ConfigurationStore _config;
    private readonly IConfigurationService _configService;
    private readonly IUiDispatcher _host;
    private readonly IGpsPipelineService _pipeline;
    private readonly ILogger<ForkExtrasService> _logger;
    // The GPS pipeline plans its U-turns with the search planner: given it when it was made (BackendServices), for this
    // backend's life. A change of the extra waits for the next start.
    private readonly bool _plannerRuns;

    // The extras off when the backend started: the virtual terminal is started (or not) once, at the start.
    private ForkExtra _offAtStart;
    // The official features this build runs before the page's choice: its default, plus AGOPENWEB_FEATURES.
    private SwitchedFeature _built;
    private bool _following;

    public ForkExtrasService(ConfigurationStore config, IConfigurationService configService, IUiDispatcher host,
        IGpsPipelineService pipeline, ILogger<ForkExtrasService> logger, TurnPlannerService? planner = null)
    {
        _config = config;
        _configService = configService;
        _host = host;
        _pipeline = pipeline;
        _logger = logger;
        _plannerRuns = planner != null;
    }

    /// <summary>
    /// The choice loaded with the settings, put in force: the official features switched off here are taken out of
    /// <see cref="FeatureSwitches.Enabled"/> (the build's default, plus <c>AGOPENWEB_FEATURES</c>) before the web server
    /// starts the virtual terminal and greets a browser. Called once, on the host loop, by the backend, after the
    /// settings are loaded.
    /// </summary>
    public void Start()
    {
        OwnerThread.Assert(_host, "The fork extras");
        _offAtStart = _config.ForkExtras.Off;
        // Made afresh: on Android and iOS the process outlives a backend, and the last one's changes with it.
        _built = FeatureSwitches.Default
            | FeatureSwitches.Parse(System.Environment.GetEnvironmentVariable(FeatureSwitches.EnvironmentVariable));
        ApplyFeatures(_offAtStart);
        if (!_following)
        {
            _config.ForkExtras.PropertyChanged += OnStoreChanged;
            _following = true;
        }
        if (_offAtStart != ForkExtras.OffByDefault)
            _logger.LogInformation("[Fork extras] {What}", ForkExtras.Describe(_offAtStart));
    }

    /// <summary>The backend's stop: the store's choice is no longer followed (on Android and iOS it outlives this backend).</summary>
    public void Stop()
    {
        if (!_following) return;
        _config.ForkExtras.PropertyChanged -= OnStoreChanged;
        _following = false;
    }

    // The choice changed in the store, by the page or by a settings reset or recovery loading the defaults: web cards
    // and AgShare follow at once, so the page never shows a feature whose commands the host refuses, or the reverse.
    private void OnStoreChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(ForkExtrasConfig.Off)) ApplyFeatures(_config.ForkExtras.Off);
    }

    // The official features in force for the choice `off`: what the build runs, less those switched off. The virtual
    // terminal is the one it started with (it is registered before the settings are read): changed at the next start.
    private void ApplyFeatures(ForkExtra off)
    {
        var atNextStart = ForkExtras.FeaturesOff(ForkExtra.VirtualTerminal);
        var offNow = (ForkExtras.FeaturesOff(off) & ~atNextStart) | (ForkExtras.FeaturesOff(_offAtStart) & atNextStart);
        // The old method's bit is the pipeline's: it plans with the planner it was given (none: the method before it),
        // whatever the page says now.
        var oldTurn = _plannerRuns ? SwitchedFeature.None : SwitchedFeature.OldUTurn;
        FeatureSwitches.Enabled = (_built & ~offNow & ~SwitchedFeature.OldUTurn) | oldTurn;
    }

    /// <summary>Whether <paramref name="extra"/> is on now.</summary>
    public bool IsOn(ForkExtra extra) => _config.ForkExtras.IsOn(extra);

    /// <summary>Whether the web command is taken now: not one of an extra switched off (<see cref="ForkExtras.OwnerOf"/>).</summary>
    public bool Takes(string cmd, string? arg = null) => ForkExtras.Takes(cmd, _config.ForkExtras.Off, arg);

    /// <summary>
    /// The page's <c>extras.set</c>: <paramref name="arg"/> is <c>key|1</c> (on) or <c>key|0</c> (off). Saves and logs
    /// a change; returns what the operator is told (a change that waits for the next start), or null.
    /// <paramref name="simulator10xOn"/> is the simulator's 10x button as it stands (the view model's, on this thread):
    /// asked of every caller, so none can switch the time-lapse under the 10x by leaving it out.
    /// </summary>
    public string? Set(string arg, bool simulator10xOn)
    {
        OwnerThread.Assert(_host, "The fork extras");
        int bar = arg.IndexOf('|');
        if (bar < 0 || ForkExtras.Find(arg[..bar]) is not { } extra) return null;
        if (OnOrOff(arg[(bar + 1)..]) is not { } on) return null;
        var off = _config.ForkExtras.Off;
        var now = on ? off & ~extra.Extra : off | extra.Extra;
        if (now == off) return null; // sent twice (a double tap): nothing to change
        // The host loop engages AutoSteer and sets the pipeline's flag, so it is read here as it stands.
        if (extra.OnlyWithAutoSteerOff && _pipeline.IsAutoSteerEngaged)
        {
            _logger.LogInformation("[Fork extras] {Name}: not switched {State}, AutoSteer is on", extra.Name,
                on ? "on" : "off");
            return $"Switch AutoSteer off first: {extra.Name} changes the steering";
        }
        if (extra.OnlyWithSimulator10xOff && simulator10xOn)
        {
            _logger.LogInformation("[Fork extras] {Name}: not switched {State}, the simulator's 10x is on", extra.Name,
                on ? "on" : "off");
            return $"Switch the simulator's 10x off first: {extra.Name} changes what it does";
        }
        _config.ForkExtras.Off = now;
        _configService.SaveAppSettings();
        _logger.LogInformation("[Fork extras] {Name}: {State}", extra.Name,
            on ? "on" : extra.Extra == ForkExtra.UTurnPlanner ? "off (the U-turn method before the planner)" : "off (as official)");

        if (extra.AtNextStart)
        {
            bool runs = (_offAtStart & extra.Extra) == 0;
            bool willRun = on;
            if (extra.Extra == ForkExtra.UTurnPlanner)
            {
                // AGOPENWEB_FEATURES=oldturn on this computer keeps it off, whatever the page says.
                runs = _plannerRuns;
                willRun = ForkExtras.PlannerAtStart(now,
                    System.Environment.GetEnvironmentVariable(FeatureSwitches.EnvironmentVariable));
                if (on && !willRun)
                    return $"{extra.Name}: stays off, AGOPENWEB_FEATURES=oldturn is set on this computer";
            }
            return runs == willRun
                ? null // back to what runs now
                : $"{extra.Name}: {(willRun ? "on" : "off")} the next time AgOpenWeb starts";
        }
        return null; // web cards and AgShare follow the store at once (OnStoreChanged)
    }

    /// <summary>
    /// The *Bar Buttons* page's <c>buttons.hide</c>: <paramref name="arg"/> is <c>key|1</c> (hidden) or <c>key|0</c>
    /// (shown), or <c>all|0</c> (every button shown). Saves and logs a change. The page hides the buttons itself (the
    /// Config frame's <c>BarButtonsHidden</c>); nothing on the host reads it. AutoSteer, the section buttons, the U-turn
    /// button and the app menu are not in <see cref="BarButtons.All"/>, so they can't be hidden.
    /// </summary>
    public void SetButton(string arg)
    {
        OwnerThread.Assert(_host, "The fork extras");
        int bar = arg.IndexOf('|');
        if (bar < 0) return;
        string key = arg[..bar];
        if (OnOrOff(arg[(bar + 1)..]) is not { } hide) return;
        var hidden = _config.ForkExtras.HiddenButtons;
        BarButton now;
        if (key == "all" && !hide) now = BarButton.None;
        else if (BarButtons.Find(key) is { } button) now = hide ? hidden | button.Button : hidden & ~button.Button;
        else return;
        if (now == hidden) return; // sent twice (a double tap): nothing to change
        _config.ForkExtras.HiddenButtons = now;
        _configService.SaveAppSettings();
        _logger.LogInformation("[Bar buttons] Hidden: {What}", BarButtons.Describe(now));
    }

    /// <summary>
    /// The *Bar Buttons* page's <c>buttons.quick</c>: <paramref name="arg"/> is <c>key|1</c> (put on the bottom bar) or
    /// <c>key|0</c> (taken off). Saves and logs a change, and answers what the operator is to be told, or null: a sixth
    /// is refused (the bar shows <see cref="QuickButtons.MostShown"/>), the choice kept as it was. The page draws the
    /// buttons itself (the Config frame's <c>QuickButtons</c>); nothing on the host reads it.
    /// </summary>
    public string? SetQuickButton(string arg)
    {
        OwnerThread.Assert(_host, "The fork extras");
        int bar = arg.IndexOf('|');
        if (bar < 0) return null;
        if (QuickButtons.Find(arg[..bar]) is not { } button) return null;
        if (OnOrOff(arg[(bar + 1)..]) is not { } on) return null;
        var shown = _config.ForkExtras.QuickButtons;
        var now = on ? shown | button.Button : shown & ~button.Button;
        if (now == shown) return null; // sent twice (a double tap): nothing to change
        if (QuickButtons.Count(now) > QuickButtons.MostShown)
            return $"Up to {QuickButtons.MostShown} quick buttons: take one off first";
        _config.ForkExtras.QuickButtons = now;
        _configService.SaveAppSettings();
        _logger.LogInformation("[Bar buttons] Quick buttons: {What}", QuickButtons.Describe(now));
        return null;
    }

    // A command's last field: exactly 1 or 0. Anything else (a page of another build, a typing slip) changes nothing:
    // read as "not 1", it switched an extra off or showed a hidden button.
    private static bool? OnOrOff(string value) => value switch { "1" => true, "0" => false, _ => null };
}
