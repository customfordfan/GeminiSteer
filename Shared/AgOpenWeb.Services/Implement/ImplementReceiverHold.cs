// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// No work without the implement's receiver (T, 30 Dec 2026): while Implement GPS is on and its position cannot be used
/// (not RTK fixed, silent, never heard), AutoSteer and the sections are off and are switched off again when anything
/// turns them on. It ends in two ways only: the receiver's position used again without a break for
/// <see cref="BackSeconds"/>, or the operator choosing to work from the tractor (<see cref="UseTractorOnly"/>, or Implement
/// GPS switched off in Network IO). The app never changes over by itself, and nothing comes back on by itself. The steer
/// wizard and Free Drive are left alone: they are set-up, done with no implement behind the tractor.
/// <para><b>Thread.</b> The host loop owns its state: its own 10 Hz timer, <see cref="Look"/> and
/// <see cref="UseTractorOnly"/>. <see cref="Problem"/> is one reference replaced whole, which the web server's threads
/// read for the Status frame. <see cref="IsWorking"/> and <see cref="TurnOff"/> are called on the host loop; the backend
/// joins them to the view model's commands.</para>
/// </summary>
public sealed class ImplementReceiverHold
{
    public const double BackSeconds = 3;

    private readonly Func<ImplementReceiverLook> _look;
    private readonly ConfigurationStore _store;
    private readonly IConfigurationService? _config;
    private readonly IUiDispatcher _host;
    private readonly ILogger _logger;
    private readonly IUiTimer _timer;
    private volatile string? _problem;
    private long _goodSince;
    private long _toldAt;

    public ImplementReceiverHold(Func<ImplementReceiverLook> look, ConfigurationStore store, IConfigurationService? config,
        IUiDispatcher host, IUiTimerFactory timers, ILogger<ImplementReceiverHold> logger)
    {
        _look = look;
        _store = store;
        _config = config;
        _host = host;
        _logger = logger;
        _timer = timers.Create();
        _timer.Interval = TimeSpan.FromMilliseconds(100);
        _timer.Tick += (_, _) => Look(Stopwatch.GetTimestamp());
    }

    /// <summary>Why work is held off, in words; null while it is not.</summary>
    public string? Problem => _problem;

    /// <summary>AutoSteer or a section is on.</summary>
    public Func<bool>? IsWorking { get; set; }

    /// <summary>AutoSteer and every section off, with the reason for the log.</summary>
    public Action<string>? TurnOff { get; set; }

    /// <summary>What the operator is told, as a toast.</summary>
    public event Action<string>? Notice;

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    /// <summary>One look at <paramref name="now"/> (<see cref="Stopwatch"/> ticks); the timer's tick, public for tests.</summary>
    public void Look(long now)
    {
        OwnerThread.Assert(_host, "The hold on work without the implement's receiver");
        var look = _look();
        if (!look.Expected) Release("Implement GPS is off");
        else if (!look.Usable)
        {
            _goodSince = 0;
            string why = look.Problem ?? "its position is not used";
            if (_problem == null)
                _logger.LogWarning("[ImplementGps] AutoSteer and the sections held off: {Why}", why);
            _problem = why;
        }
        else if (_problem != null)
        {
            if (_goodSince == 0) _goodSince = now;
            if ((now - _goodSince) / (double)Stopwatch.Frequency >= BackSeconds) Release("the receiver's position is used again");
        }

        if (_problem == null || IsWorking?.Invoke() != true) return;
        try
        {
            TurnOff?.Invoke("the implement receiver is not usable: " + _problem);
            if (_toldAt == 0 || (now - _toldAt) / (double)Stopwatch.Frequency >= BackSeconds)
            {
                _toldAt = now;
                Notice?.Invoke("AutoSteer and sections are off: the implement receiver has a problem.");
            }
        }
        catch (Exception ex)
        {   // never out of the timer: tried again at the next look
            _logger.LogError(ex, "[ImplementGps] AutoSteer and the sections could not be held off; tried again");
        }
    }

    /// <summary>The operator's own choice to work from the tractor: Implement GPS off, saved. Nothing while nothing is
    /// held (a press that came late, the receiver back meanwhile).</summary>
    public void UseTractorOnly()
    {
        OwnerThread.Assert(_host, "The hold on work without the implement's receiver");
        if (_problem == null || !_store.Connections.ImplementGpsEnabled) return;
        _store.Connections.ImplementGpsEnabled = false;
        _config?.SaveAppSettings();
        Release("the operator chose the tractor only");
        Notice?.Invoke("Implement GPS is off: working from the tractor only. Turn it on again in Network IO.");
    }

    private void Release(string why)
    {
        _goodSince = 0;
        if (_problem == null) return;
        _problem = null;
        _logger.LogInformation("[ImplementGps] AutoSteer and the sections may be switched on again: {Why}", why);
    }
}
