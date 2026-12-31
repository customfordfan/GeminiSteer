// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using AgOpenWeb.Services.DataQuality;

namespace AgOpenWeb.Services.Implement;

/// <summary>What the implement's receiver is giving now, for <see cref="ImplementReceiverSensor"/>.</summary>
/// <param name="Expected">Implement GPS is on: a receiver is meant to be there.</param>
/// <param name="Usable">Its position is heard and used.</param>
/// <param name="Drops">How often its position stopped being used since the app started: a drop-out that
/// began and ended between two looks is still told.</param>
/// <param name="Problem">Why it is not usable, in words; null when it is.</param>
/// <param name="Trailed">The tool is trailed, so its sections and strips go by this receiver.</param>
public readonly record struct ImplementReceiverLook(bool Expected, bool Usable, int Drops, string? Problem, bool Trailed);

/// <summary>
/// Is the implement's receiver, once Implement GPS is on, giving a position the app can use? The operator is told when it
/// drops out (with an alarm), and once it is back: the app never goes on without it silently (T). A drop-out is told at
/// once (the follower has already waited a second); one that was never usable after <see cref="StartSeconds"/>. It is back
/// after <see cref="BackSeconds"/> without a break, so a position at the edge of RTK is not told over and over.
/// <para><b>Thread.</b> Read on the host loop only, by the <see cref="DataQualityMonitor"/>.</para>
/// </summary>
public sealed class ImplementReceiverSensor : IDataSensor
{
    public const double StartSeconds = 10, BackSeconds = 3;

    private readonly Func<ImplementReceiverLook> _look;
    private readonly Action _alarm;
    private ImplementReceiverLook _last;
    private bool _faulty, _wasUsable;
    private long _badSince, _goodSince;
    private int _drops;
    private string _problem = "";

    public ImplementReceiverSensor(Func<ImplementReceiverLook> look, Action alarm)
    {
        _look = look;
        _alarm = alarm;
    }

    public string Name => "Implement receiver";

    public string Advice =>
        "AutoSteer and the sections stay off until it is back. To work without it, switch Implement GPS off in Network IO";

    public string Recovered => "its position is used again";

    public int Faults { get; private set; }

    public string Describe() => _problem;

    public string Figures() => _last.Usable ? "position used" : _problem.Length > 0 ? _problem : "nothing to judge";

    public DataReading Read(long now)
    {
        var look = _look();
        _last = look;
        if (!look.Expected)
        {
            Reset();
            _drops = look.Drops;
            return new DataReading(Name, DataFinding.NoData, false, 0, 0, 0);
        }
        bool dropped = look.Drops != _drops;
        _drops = look.Drops;
        if (look.Problem != null) _problem = look.Problem;
        else if (dropped) _problem = "its position dropped out for a moment";

        if (look.Usable)
        {
            _wasUsable = true;
            _badSince = 0;
            if (_goodSince == 0 || dropped) _goodSince = now;
            if (_faulty && Seconds(_goodSince, now) >= BackSeconds) _faulty = false;
        }
        else
        {
            _goodSince = 0;
            if (_badSince == 0) _badSince = now;
        }

        bool fault = dropped || !look.Usable && (_wasUsable || Seconds(_badSince, now) >= StartSeconds);
        if (fault && !_faulty)
        {
            _faulty = true;
            Faults++;
            _alarm();
        }
        return new DataReading(Name, look.Usable ? DataFinding.Used : DataFinding.NotUsed, _faulty, 0, 0, 0);
    }

    public void Reset()
    {
        _faulty = false;
        _wasUsable = false;
        _badSince = 0;
        _goodSince = 0;
        _problem = "";
    }

    private static double Seconds(long from, long to) => (double)(to - from) / Stopwatch.Frequency;
}
