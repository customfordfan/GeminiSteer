// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Fields;

/// <summary>
/// Low obstacles (a ditch, a drain: <see cref="ObstacleLevel.Low"/>; fork only): an obstacle made soft, low or hard
/// from the boundary list, and the operator told whether the implement loaded passes over the open field's low
/// obstacles (<see cref="ToolConfig.MayPassOverLowObstacles"/>). The view model loads and saves the field for the
/// list's command and hands the change here (<c>MainViewModel.RemoteEditObstacle</c>); it holds nothing of this.
///
/// <para><b>Thread.</b> The host loop owns its one piece of state, what the operator was last told: the list's
/// command comes there from the web wiring, and <see cref="Tick"/> runs there on its own 5 Hz timer, started and
/// stopped by the backend (<c>WebBackend.StartServices</c>, <c>StopServices</c>); debug and test builds fail a
/// write from another thread. It reads the open field's boundary (<see cref="FieldState"/>, the one piece of the
/// application state it is given: a service takes no <c>ApplicationState</c>, CONTRIBUTING, Threading Model) and the
/// tool (<see cref="ConfigurationStore"/>), both written on the host loop. <see cref="Notice"/> is raised there too.
/// Nothing is kept per field: the tick reads the field open now, so a field closed is said nothing and another one
/// opened with low obstacles is told afresh, even straight after one with the same low obstacles, or the same field
/// opened again, with no tick between (what was told is about the field it was told for).</para>
/// </summary>
public sealed class LowObstacleService
{
    private readonly FieldState _field;
    private readonly ConfigurationStore _config;
    private readonly IUiDispatcher _host;
    private readonly ILogger<LowObstacleService> _logger;
    private readonly IUiTimer _timer;

    // What the operator was last told about the low obstacles of the open field: "pass:" and their names when the
    // implement loaded passes over them, "keep:" when it keeps out, "" with none.
    private string _told = "";
    // The field it was told about: another field opened (the same one opened again too) is told afresh. Without it a
    // field opened straight after one with the same low obstacles' names, with no tick between, was told nothing
    // (Sourcery on fork #396).
    private object? _toldField;

    public LowObstacleService(FieldState field, ConfigurationStore config, IUiDispatcher host,
        IUiTimerFactory timers, ILogger<LowObstacleService> logger)
    {
        _field = field;
        _config = config;
        _host = host;
        _logger = logger;
        _timer = timers.Create();
        _timer.Interval = TimeSpan.FromMilliseconds(200); // the view model's status tick, where it ran before
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>What the operator is told, as a toast (the backend joins it to the view model's
    /// <c>ReportFailure</c>). Raised on the host loop.</summary>
    public event Action<string>? Notice;

    /// <summary>Start the 5 Hz tick. Called once, on the host loop, by the backend.</summary>
    public void Start() => _timer.Start();

    /// <summary>Stop the tick, when the backend stops.</summary>
    public void Stop() => _timer.Stop();

    /// <summary>
    /// Inner boundary <paramref name="inner"/> of <paramref name="boundary"/> (-1: the list row is not an obstacle)
    /// becomes soft, low (a ditch) or hard. Only an obstacle is low: the outer boundary is hard or soft, set with the
    /// hard toggle. A low obstacle is hard for the tractor and, unless the implement's tool profile passes over low
    /// obstacles, for the implement too. Returns whether it changed, so the field is to be saved, and what to say.
    /// </summary>
    public (bool Changed, string? Say) SetLevel(Boundary boundary, int inner, ObstacleLevel level)
    {
        OwnerThread.Assert(_host, "An obstacle's level");
        if (inner < 0) return (false, level == ObstacleLevel.Low ? "Only an obstacle can be low" : null);
        var obstacle = boundary.InnerBoundaries[inner];
        if (obstacle.Level == level) return (false, null); // sent twice (a double tap): nothing to change
        obstacle.Level = level;
        _logger.LogInformation("[Boundary] Inner {N} is now {Level}", inner + 1, level);
        return (true, $"Inner {inner + 1}: {level.ToName()}");
    }

    /// <summary>
    /// 5 Hz: the operator is told when the implement loaded passes over low obstacles (a ditch) of the open field:
    /// when a field opens with some, when another tool profile is loaded or its mark or mount changes, and when an
    /// obstacle is made low; and when an implement that passed over them no longer does. Read at the tick, not on
    /// each property: a change of mount sets the mount flags one at a time and would be told twice.
    /// </summary>
    public void Tick()
    {
        OwnerThread.Assert(_host, "What the operator was told about low obstacles");
        if (!ReferenceEquals(_field.ActiveField, _toldField))
        {
            _toldField = _field.ActiveField;
            _told = "";
        }
        var inners = _field.CurrentBoundary?.InnerBoundaries;
        var names = new List<string>();
        // Fork Extras › Go around, low obstacles and the obstacle tools, switched off: no obstacle is low, as official.
        if (inners != null && _config.ForkExtras.IsOn(ForkExtra.Obstacles))
            for (int i = 0; i < inners.Count; i++)
                if (inners[i].IsLow && inners[i].IsValid) names.Add($"Inner {i + 1}");
        bool passes = _config.Tool.MayPassOverLowObstacles;
        string told = names.Count == 0 ? "" : (passes ? "pass:" : "keep:") + string.Join(", ", names);
        if (told == _told) return;
        bool passedBefore = _told.StartsWith("pass:", StringComparison.Ordinal);
        _told = told;
        if (names.Count == 0) return;
        string message = passes
            ? (names.Count == 1
                ? $"This implement passes over the low obstacle {names[0]}: the tractor keeps out of it"
                : $"This implement passes over the low obstacles {string.Join(", ", names)}: the tractor keeps out of them")
            : passedBefore ? "This implement keeps out of the low obstacles" : "";
        if (message.Length == 0) return;
        _logger.LogInformation("[Boundary] {Message}", message);
        Notice?.Invoke(message);
    }
}
