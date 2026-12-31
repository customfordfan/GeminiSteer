// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Threading;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Timing;

namespace AgOpenWeb.Services.Implement;

/// <summary>What the host loop gives the GPS cycle for steering the tractor for the implement.</summary>
public sealed record ImplementSteerSettings(bool On, string? WhyNot, int Stamp, string Pair,
    bool RollInvert, double RollZero)
{
    /// <summary>TEMPORARY (TemporaryTuning): the learning numbers in force.</summary>
    public TemporaryTuning Tune { get; init; } = TemporaryTuning.Default;
}

/// <summary>An implement fix as the steering takes it: the fix, the motion clock's seconds when it was heard, and whether
/// the app's simulator's implement sent it.</summary>
public readonly record struct HeardImplementFix(ImplementGpsFix Fix, double HeardS, bool Simulated = false);

/// <summary>What the cycle's steering for the implement shows (Claudesteer's UI card &amp; lightbar): one object replaced whole.</summary>
/// <param name="On">The setting is on.</param>
/// <param name="Steering">It steers the tractor now (AutoSteer on a line, every input healthy).</param>
/// <param name="WhyNot">Why it can't steer with these settings (the setting's own refusal), or null.</param>
/// <param name="Settled">The estimator has settled: the planner steers from it.</param>
/// <param name="MapUsed">The ground map ahead is used.</param>
/// <param name="LearningUsed">What was learned of the ground is used.</param>
/// <param name="RollBorrowed">The implement has no roll sensor: its roll is borrowed from the tractor's track.</param>
/// <param name="TractorRoll">The tractor's roll correction is there (dual antenna or IMU).</param>
/// <param name="MeasuredErrorM">The working point's distance right of its line now, metres (NaN: not known).</param>
/// <param name="PredictedErrorM">The largest the plan expects over its horizon, metres (NaN: no plan).</param>
/// <param name="Confidence">How much of the plan is used (0 to 1).</param>
/// <param name="MapTrust">How much the map is trusted, 0 to 1.</param>
/// <param name="LearnedGain">Learned model trust / sample indicator.</param>
/// <param name="SolveMs">The last plan's time, milliseconds.</param>
/// <param name="PathE">The working point's predicted path, east (the cycle's plane, the Offset Fix added); null: none.</param>
/// <param name="PathN">The same, north.</param>
/// <param name="AverageErrorM">The working point's average distance from its line, metres, either side (NaN: none yet).</param>
/// <param name="BorrowedRollDeg">With no roll sensor on the implement, the roll borrowed for it from the tractor's track
/// with its last fix, degrees, + right side down (NaN: none, or it has its own).</param>
public sealed record ImplementSteerView(bool On, bool Steering, string? WhyNot, bool Settled, bool MapUsed, bool LearningUsed,
    bool RollBorrowed, bool TractorRoll, double MeasuredErrorM, double PredictedErrorM, double Confidence, double MapTrust,
    double LearnedGain, double SolveMs, float[]? PathE, float[]? PathN, double AverageErrorM = double.NaN,
    double BorrowedRollDeg = double.NaN)
{
    public static readonly ImplementSteerView Off = new(false, false, null, false, false, false, false, false,
        double.NaN, double.NaN, 0, 0, 0, 0, null, null);
}

/// <summary>A stop: its cause in words and the log block for forensic diagnostics.</summary>
public sealed record ImplementSteerStopReport(string Text, string LogBlock, bool IsSetupFault = false);

/// <summary>
/// Thread-safe bridge between <see cref="ImplementSteerService"/>, <see cref="ImplementGpsService"/>,
/// <see cref="ClaudesteerImplementReceiverBridge"/>, and the GPS cycle (<c>GpsPipelineService</c>).
/// </summary>
public sealed class ImplementSteerLink
{
    /// <summary>Implement fixes waiting for the cycle: 5 s at 20 Hz; the oldest go first.</summary>
    public const int MaxQueued = 100;

    private ImplementSteerSettings _settings = new(false, null, 0, "", false, 0);
    private ImplementSteerView _view = ImplementSteerView.Off;
    private readonly object _fixLock = new();
    private readonly HeardImplementFix[] _fixes = new HeardImplementFix[MaxQueued];
    private int _fixHead;
    private int _fixCount;
    private readonly ConcurrentQueue<ImplementSteerStopReport> _stops = new();

    public ImplementSteerSettings Settings
    {
        get => Volatile.Read(ref _settings);
        set => Volatile.Write(ref _settings, value);
    }

    public ImplementSteerView View
    {
        get => Volatile.Read(ref _view);
        set => Volatile.Write(ref _view, value);
    }

    private string _learningNow = "";

    /// <summary>TEMPORARY (the live feed): what the learning has worked out, a line of JSON the cycle writes once a
    /// second.</summary>
    public string LearningNow
    {
        get => Volatile.Read(ref _learningNow);
        set => Volatile.Write(ref _learningNow, value);
    }

    /// <summary>An implement fix heard (the receiver's task, or the host loop for the simulator's). Kept only while the
    /// setting is on.</summary>
    public void Heard(ImplementGpsFix fix) => Heard(fix, simulated: false);

    /// <inheritdoc cref="Heard(ImplementGpsFix)"/>
    public void Heard(ImplementGpsFix fix, bool simulated) => Heard(fix, simulated, 0);

    /// <inheritdoc cref="Heard(ImplementGpsFix)"/>
    /// <param name="instant">The motion-clock instant (ticks) the fix stands for, 0 for the instant it is heard at: the
    /// simulator's time-lapse fixes are driven in bursts, and a sentence stamped later than its fix is held by the cycle
    /// until a later fix, so the implement read as lost (fork only).</param>
    public void Heard(ImplementGpsFix fix, bool simulated, long instant)
    {
        if (!Settings.On) return;
        long ts = instant != 0 ? instant : MotionClock.GetTimestamp();
        var entry = new HeardImplementFix(fix, ts / (double)Clock.Current.Frequency, simulated);
        lock (_fixLock)
        {
            int tail = (_fixHead + _fixCount) % MaxQueued;
            _fixes[tail] = entry;
            if (_fixCount == MaxQueued)
            {
                _fixHead = (_fixHead + 1) % MaxQueued;
            }
            else
            {
                _fixCount++;
            }
        }
    }

    public bool TryTakeFix(out HeardImplementFix fix)
    {
        lock (_fixLock)
        {
            if (_fixCount == 0)
            {
                fix = default;
                return false;
            }

            fix = _fixes[_fixHead];
            _fixHead = (_fixHead + 1) % MaxQueued;
            _fixCount--;
            return true;
        }
    }

    /// <summary>Clears any queued implement fixes when passive steering is disabled.</summary>
    public void ClearQueuedFixes()
    {
        lock (_fixLock)
        {
            _fixHead = 0;
            _fixCount = 0;
        }
    }

    /// <summary>The last tractor fix the cycle saw, whatever the setting: when (the monotonic clock's milliseconds,
    /// 0: none yet), whether it had the tractor's roll (dual antenna or IMU) and RTK fixed.</summary>
    public long LastFixMs { get => Interlocked.Read(ref _lastFixMs); private set => Interlocked.Exchange(ref _lastFixMs, value); }
    public bool LastFixHadRoll => _lastFixRoll;
    public bool LastFixRtk => _lastFixRtk;
    private long _lastFixMs;
    private volatile bool _lastFixRoll, _lastFixRtk;

    /// <summary>The cycle's tractor fix (its thread).</summary>
    public void SawTractorFix(bool roll, bool rtk)
    {
        _lastFixRoll = roll;
        _lastFixRtk = rtk;
        LastFixMs = Environment.TickCount64;
    }

    public void ReportStop(ImplementSteerStopReport report) => _stops.Enqueue(report);
    public bool TryTakeStop(out ImplementSteerStopReport report) => _stops.TryDequeue(out report!);

    private int _resets;

    /// <summary>How many times the operator reset what was learned.</summary>
    public int Resets => Volatile.Read(ref _resets);

    public void ForgetLearned() => Interlocked.Increment(ref _resets);
}
