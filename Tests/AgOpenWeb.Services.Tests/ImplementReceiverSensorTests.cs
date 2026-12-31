// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using AgOpenWeb.Services.DataQuality;
using AgOpenWeb.Services.Implement;

namespace AgOpenWeb.Services.Tests;

/// <summary>The operator is told when the implement's receiver drops out, and when it is back (T: never silently).</summary>
[TestFixture]
public class ImplementReceiverSensorTests
{
    private ImplementReceiverLook _look;
    private int _alarms;
    private ImplementReceiverSensor _sensor = null!;
    private DataQualityMonitor _monitor = null!;
    private List<DataChange> _changes = null!;

    [SetUp]
    public void SetUp()
    {
        _alarms = 0;
        _changes = new List<DataChange>();
        _sensor = new ImplementReceiverSensor(() => _look, () => _alarms++);
        _monitor = new DataQualityMonitor();
        _monitor.Add(_sensor);
        _monitor.Changed += (_, _, change) => _changes.Add(change);
    }

    private void At(double seconds, bool usable, int drops = 0, bool expected = true)
    {
        _look = new ImplementReceiverLook(expected, usable, drops, usable ? null : "no position from it", true);
        _monitor.Judge((long)((100 + seconds) * Stopwatch.Frequency));
    }

    [Test]
    public void A_drop_out_is_told_at_once_with_an_alarm_and_once()
    {
        At(0, true);
        At(1, false);
        At(2, false);
        Assert.Multiple(() =>
        {
            Assert.That(_changes, Is.EqualTo(new[] { DataChange.FaultBegan }));
            Assert.That(_alarms, Is.EqualTo(1));
            Assert.That(_sensor.Describe(), Is.EqualTo("no position from it"));
            Assert.That(_sensor.Advice, Does.Contain("switch Implement GPS off"));
            Assert.That(_sensor.Advice, Does.StartWith("AutoSteer and the sections stay off"));
        });
    }

    [Test]
    public void One_that_began_and_ended_between_two_looks_is_told_too()
    {
        At(0, true);
        At(1, true, drops: 1);
        Assert.That(_changes, Is.EqualTo(new[] { DataChange.FaultBegan }));
    }

    [Test]
    public void It_is_back_after_three_seconds_without_a_break()
    {
        At(0, true);
        At(1, false);
        At(2, true);
        At(4, true);
        Assert.That(_changes, Has.Count.EqualTo(1), "not yet");
        At(5, true);
        Assert.That(_changes, Is.EqualTo(new[] { DataChange.FaultBegan, DataChange.FaultEnded }));
        Assert.That(_alarms, Is.EqualTo(1));
    }

    [Test]
    public void A_receiver_never_there_is_told_after_ten_seconds()
    {
        At(0, false);
        At(9, false);
        Assert.That(_changes, Is.Empty);
        At(10, false);
        Assert.That(_changes, Is.EqualTo(new[] { DataChange.FaultBegan }));
    }

    [Test]
    public void With_Implement_GPS_off_nothing_is_said()
    {
        for (int t = 0; t < 30; t++) At(t, false, expected: false);
        Assert.That(_changes, Is.Empty);
        Assert.That(_alarms, Is.EqualTo(0));
    }
}
