// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;

namespace AgOpenWeb.Services.AutoSteer;

/// <summary>
/// Each implement's own steer angle in work (fork only; Fork Extras › <c>steerTrim</c>, Tool › Switches ›
/// <see cref="ToolConfig.SteerTrimInWork"/>): the angle is added to what the guidance asks while the work switch says the
/// implement is in work, so the WAS zero stays the tractor's own (set with the implement lifted) and a drill that pulls
/// the tractor to one side keeps it on its line too. The rule (the hold that ignores short drops, the ramp, the settling
/// time) is <see cref="SteerTrim"/>; the angle is added by <see cref="IAutoSteerService.SetSteerTrim"/> (forward only,
/// with AutoSteer on). Smart WAS reads <see cref="Work"/> to learn the tractor's zero from the readings lifted and the
/// implement's angle from those in work.
/// <para><b>A work switch not heard is not in work</b> (Sourcery on fork #662): the level is the last one set, so the
/// service also asks whether its source is heard: the implement's board (<see cref="ImplementGpsService.WorkInputHeard"/>)
/// when it owns the work switch, else the steer module's PGN 253 (<see cref="IAutoSteerService.LastSteerReading"/>, a new
/// one in the last <see cref="SilentSeconds"/>). Not heard, the angle eases out and Smart WAS keeps no reading as lifted
/// or in work (<see cref="SteerTrim"/>).</para>
/// <para><b>Thread.</b> The host loop owns the rule: <see cref="Tick"/> runs there on its own 10 Hz timer, started and
/// stopped by the backend (<c>WebBackend.StartServices</c>, <c>StopServices</c>), and reads the tool, the Fork Extras,
/// the work switch's level (<see cref="IModuleCommunicationService.WorkSwitchHigh"/>, set by the view model on the
/// host loop at each GPS cycle, from PGN 253 or the implement's own GPS board) and whether it is heard; debug and test
/// builds fail a step from another thread. What it found is published as two single fields (volatile): the angle, read by AutoSteer on the GPS
/// cycle's thread, and <see cref="Work"/>, read by Smart WAS on the PGN 253 receive thread.</para>
/// </summary>
public sealed class SteerTrimService : ISteerTrimState
{
    /// <summary>How often the host loop steps the rule.</summary>
    public static readonly TimeSpan StepInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The steer module's work switch is not heard once no PGN 253 came for this long (the implement board's
    /// own rule, <see cref="ImplementWorkSwitch.SilentMs"/>, is the same 2 s).</summary>
    public const double SilentSeconds = 2.0;

    private readonly ConfigurationStore _store;
    private readonly IModuleCommunicationService _modules;
    private readonly IAutoSteerService _autoSteer;
    private readonly IUiDispatcher _host;
    private readonly IUiTimer _timer;
    private readonly IClock? _clock;
    private readonly ImplementGpsService? _implementGps;
    private readonly SteerTrim _rule = new();
    private long _lastStep;
    private bool _stepped;
    private long _pgn253Ticks = long.MinValue; // the last PGN 253 seen (its own stamp) and when this service saw it
    private long _pgn253SeenAt;
    private bool _pgn253Seen;
    private int _work;           // SteerWork, published
    private double _appliedDeg;  // published

    public SteerTrimService(ConfigurationStore store, IModuleCommunicationService modules, IAutoSteerService autoSteer,
        IUiDispatcher host, IUiTimerFactory timers, IClock? clock = null, ImplementGpsService? implementGps = null)
    {
        _store = store;
        _modules = modules;
        _autoSteer = autoSteer;
        _host = host;
        _clock = clock;
        _implementGps = implementGps;
        _timer = timers.Create();
        _timer.Interval = StepInterval;
        _timer.Tick += (_, _) => Tick();
    }

    private IClock Time => _clock ?? Clock.Current;

    /// <inheritdoc/>
    public SteerWork Work => (SteerWork)Volatile.Read(ref _work);

    /// <inheritdoc/>
    public double AppliedDeg => Volatile.Read(ref _appliedDeg);

    /// <summary>Start the 10 Hz step. Called once, on the host loop, by the backend.</summary>
    public void Start() => _timer.Start();

    /// <summary>Stop the step when the backend stops: nothing is added any more, and a start again begins from nothing
    /// (Sourcery on fork #662: the rule kept its angle and state).</summary>
    public void Stop()
    {
        _timer.Stop();
        _rule.Reset();
        _stepped = false;
        _pgn253Seen = false;
        _pgn253Ticks = long.MinValue;
        _autoSteer.SetSteerTrim(0);
        Volatile.Write(ref _appliedDeg, 0);
        Volatile.Write(ref _work, (int)SteerWork.NotSplit);
    }

    /// <summary>One step of the rule, on the host loop: what the work switch says now, the tool's angle, the time since
    /// the last step. The tests drive it.</summary>
    public void Tick()
    {
        OwnerThread.Assert(_host, "The steer angle in work");
        long now = Time.GetTimestamp();
        double dt = _stepped ? Time.ElapsedSeconds(_lastStep, now) : 0;
        _lastStep = now;
        _stepped = true;

        var tool = _store.Tool;
        bool on = _store.ForkExtras.IsOn(ForkExtra.SteerTrim);
        bool splits = on && tool.IsWorkSwitchEnabled;
        // In work as Tool › Switches › Work switch reads it (ModuleCommunicationService.CheckWorkSwitch).
        bool inWork = _modules.WorkSwitchHigh != tool.IsWorkSwitchActiveLow;
        _rule.Step(splits, inWork, on ? tool.SteerTrimInWork : 0, dt, WorkSwitchHeard(now));

        _autoSteer.SetSteerTrim(_rule.AppliedDeg);
        Volatile.Write(ref _appliedDeg, _rule.AppliedDeg);
        Volatile.Write(ref _work, (int)_rule.Work);
    }

    // The work switch's source heard now: the implement's board when it owns the switch, else the steer module, whose
    // PGN 253 is followed by its own stamp (a new one seen is timed by this service's clock, so a test's clock works).
    private bool WorkSwitchHeard(long now)
    {
        long ticks = _autoSteer.LastSteerReading.ReceivedTicks;
        if (ticks != long.MinValue && ticks != _pgn253Ticks)
        {
            _pgn253Ticks = ticks;
            _pgn253SeenAt = now;
            _pgn253Seen = true;
        }
        if (_implementGps is { OwnsWorkSwitch: true } board) return board.WorkInputHeard;
        return _pgn253Seen && Time.ElapsedSeconds(_pgn253SeenAt, now) < SilentSeconds;
    }
}
