// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// Host-loop facade for Claudesteer's UI seam (Network IO › Implement GPS ›
/// <i>Steer the tractor for the implement</i> and Tool › Type › <i>Reset implement learning</i>).
/// Delegates the actual MPC/Kalman/Sparse-GP steering and pairing persistence to GeminiSteer's
/// <see cref="IPassiveImplementSteerService"/>.
/// Host-loop thread owns mutable state and timers; the GPS cycle reads immutable settings snapshots
/// and posts fixes/stop reports across <see cref="ImplementSteerLink"/>.
/// </summary>
public sealed class ImplementSteerService
{
    public const string FolderName = "ImplementSteer";
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>A tractor fix older than this is no fix to switch the setting on with.</summary>
    public const long FixFreshMs = 2000;

    private readonly ConfigurationStore _store;
    private readonly IUiDispatcher _host;
    private readonly IGpsPipelineService? _pipeline;
    private readonly IPassiveImplementSteerService? _passiveSteer;
    private readonly ILogger? _log;
    private readonly IUiTimer _timer;
    private bool _stopped;

    public ImplementSteerService(
        ConfigurationStore store,
        IUiDispatcher host,
        IUiTimerFactory timers,
        IGpsPipelineService? pipeline = null,
        ILoggerFactory? logs = null,
        IPassiveImplementSteerService? passiveSteer = null,
        ImplementSteerLink? link = null,
        string? folder = null)
    {
        _store = store;
        _host = host;
        _pipeline = pipeline;
        _passiveSteer = passiveSteer;
        _log = logs?.CreateLogger("ImplementSteer");
        Folder = folder ?? Path.Combine(AppDataRoot.Documents, FolderName);
        Link = link ?? new ImplementSteerLink();
        _timer = timers.Create();
        _timer.Interval = TickInterval;
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>Where what each pair learned is kept.</summary>
    public string Folder { get; }

    /// <summary>TEMPORARY (the tuning page): the learning numbers in force, given to the cycle at the next look.</summary>
    public AgOpenWeb.Models.ImplementSteer.TemporaryTuning Tune { get; set; } = AgOpenWeb.Models.ImplementSteer.TemporaryTuning.Default;

    /// <summary>The link the GPS cycle and Implement GPS receiver share.</summary>
    public ImplementSteerLink Link { get; }

    /// <summary>What the screens show (projected from <see cref="IPassiveImplementSteerService"/> at 5 Hz).</summary>
    public ImplementSteerView View => Link.View;

    /// <summary>Something the operator must be told (a toast), on the host loop.</summary>
    public event Action<string>? Notice;

    public void Start()
    {
        _passiveSteer?.Start();
        Tick();
        _timer.Start();
    }

    /// <summary>Stops the 5 Hz timer and flushes any dirty learned pairing or terrain map data.</summary>
    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _timer.Stop();
        _passiveSteer?.Stop();
    }

    /// <summary>The operator's switch. Keeps Claudesteer's exact refusal rules and operator toasts.</summary>
    public string? Set(bool on)
    {
        OwnerThread.Assert(_host, "Implement steering's switch");
        var c = _store.Connections;
        if (c.ImplementSteerEnabled == on) return null;

        string? refused = null;
        if (_pipeline?.IsAutoSteerEngaged == true)
            refused = "Turn AutoSteer off first: the steering is never changed under the tractor";
        else if (on)
        {
            refused = ProfileChain.WhyNot(_store.Vehicle, _store.Tool, c, _store.Guidance);
            long age = Environment.TickCount64 - Link.LastFixMs;
            if (refused is null && (Link.LastFixMs == 0 || age > FixFreshMs))
                refused = "No GPS fix from the tractor";
            else if (refused is null && !Link.LastFixHadRoll)
                refused = "The tractor has no roll: steering for the implement needs a dual antenna or an IMU on the tractor";
            else if (refused is null && !Link.LastFixRtk)
                refused = "The tractor's GPS is not RTK fixed";
        }

        if (refused is not null)
        {
            string text = (on ? "Steering for the implement not switched on: " : "Steering for the implement not switched off: ") + refused;
            _log?.LogInformation("[Implement steer] {Text}", text);
            Notice?.Invoke(text);
            return refused;
        }

        c.ImplementSteerEnabled = on;
        _log?.LogInformation("[Implement steer] Switched {OnOff}", on ? "on" : "off");
        Tick();
        return null;
    }

    /// <summary>Resets what the active (Vehicle, Tool) pairing learned in GeminiSteer's passive steering engine.</summary>
    public string? ResetLearning()
    {
        OwnerThread.Assert(_host, "Implement steering's reset of what was learned");
        string? refused = null;
        if (_pipeline?.IsAutoSteerEngaged == true)
            refused = "Turn AutoSteer off first: the steering is never changed under the tractor";
        else if (!_store.Connections.ImplementSteerEnabled)
            refused = "Steering for the implement is not switched on";

        if (refused is not null)
        {
            string text = "What the implement learned was not reset: " + refused;
            _log?.LogInformation("[Implement steer] {Text}", text);
            Notice?.Invoke(text);
            return refused;
        }

        _passiveSteer?.ResetLearnedModel();
        Link.ForgetLearned();
        _log?.LogInformation("[Implement steer] What {Vehicle}+{Tool} learned was reset by the operator",
            _store.ActiveVehicleProfileName, _store.ActiveToolProfileName);
        Notice?.Invoke("What this implement learned was forgotten: the steering starts again from the physics alone");
        return null;
    }

    /// <summary>The 5 Hz look: sync settings to the link, drain stop reports into toasts, and untick when Implement GPS turns off.</summary>
    internal void Tick()
    {
        OwnerThread.Assert(_host, "Implement steering's tick");
        var v = _store.Vehicle;
        var t = _store.Tool;
        var c = _store.Connections;
        var g = _store.Guidance;

        if (c.ImplementSteerEnabled && !c.ImplementGpsEnabled && _pipeline?.IsAutoSteerEngaged != true)
        {
            c.ImplementSteerEnabled = false;
            _log?.LogInformation("[Implement steer] Switched off: Implement GPS was switched off");
        }

        bool on = c.ImplementSteerEnabled;
        string? why = ProfileChain.WhyNot(v, t, c, g);
        int stamp = why is null ? ProfileChain.Stamp(v, t, c, g, _store.AutoSteer, _store.Calibrations) : 0;
        string pair = (_store.ActiveVehicleProfileName ?? "") + "+" + (_store.ActiveToolProfileName ?? "");
        var now = Link.Settings;
        if (now.On != on || now.WhyNot != why || now.Stamp != stamp || now.Pair != pair
            || !ReferenceEquals(now.Tune, Tune)
            || now.RollInvert != c.ImplementGpsRollInvert || now.RollZero != c.ImplementGpsRollZero)
        {
            Link.Settings = new ImplementSteerSettings(on, why, stamp, pair, c.ImplementGpsRollInvert, c.ImplementGpsRollZero) { Tune = Tune };
        }

        while (Link.TryTakeStop(out var stop))
        {
            _log?.LogWarning("{Block}", stop.LogBlock);
            if (!stop.IsSetupFault || on) Notice?.Invoke(stop.Text);
        }
    }
}
