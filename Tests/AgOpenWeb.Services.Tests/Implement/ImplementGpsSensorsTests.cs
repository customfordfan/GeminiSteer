// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using AgOpenWeb.Services.DataQuality;
using AgOpenWeb.Services.Implement;

namespace AgOpenWeb.Services.Tests.Implement;

/// <summary>
/// What the implement's GPS board sends (UDP 9990) is judged as the tractor's receiver is: whether its positions arrive as
/// they are sent, each newer than the one before, as often as needed and whole.
/// </summary>
[TestFixture]
public class ImplementGpsSensorsTests
{
    private const int Positions = 0, Times = 1, Rate = 2, Sentences = 3;
    private static readonly IPAddress Board = IPAddress.Parse("192.168.5.60"), Other = IPAddress.Parse("192.168.5.61");

    private double _tractorHz;
    private ImplementGpsSensors _sensors = null!;
    private ImplementGpsReceiver _receiver = null!;
    private double _now;

    [SetUp]
    public void SetUp()
    {
        _tractorHz = 10;
        _sensors = new ImplementGpsSensors(() => _tractorHz);
        _receiver = new ImplementGpsReceiver { Sensors = _sensors };
        _now = 100;
    }

    [TearDown]
    public void TearDown() => _receiver.Dispose();

    private static byte[] Sentence(double seconds, bool withPosition = true, bool damaged = false)
    {
        int cs = (int)Math.Round(seconds * 100);
        string time = string.Create(CultureInfo.InvariantCulture, $"16{cs / 6000 % 60:00}{cs / 100 % 60:00}.{cs % 100:00}");
        string place = withPosition ? "3924.9000000,N,00731.8000000,W,4" : ",,,,0";
        string body = $"PANDA,{time},{place},12,0.7,341.9,1.2,4.8,2217,31,-12,5,W1";
        int sum = 0;
        foreach (char c in body) sum ^= c;
        if (damaged) body = body.Replace("341.9", "3#1.9");
        return Encoding.ASCII.GetBytes($"${body}*{sum:X2}\r\n");
    }

    private void Take(byte[] sentence, IPAddress? from = null) =>
        _receiver.Take(sentence, (long)(_now * 1000), from ?? Board, (long)(_now * Stopwatch.Frequency));

    /// <summary>The board sending ten times a second (or every <paramref name="every"/>th of those) for
    /// <paramref name="seconds"/>, each sensor read once a second.</summary>
    private DataReading[] Run(double seconds, int every = 1, Func<int, bool>? lost = null, Func<int, byte[]?>? also = null)
    {
        var read = new DataReading[4];
        for (int n = 1; n <= (int)Math.Round(seconds * 10); n++)
        {
            _now += 0.1;
            if (n % every == 0 && lost?.Invoke(n) != true) Take(Sentence(_now));
            if (also?.Invoke(n) is { } more) Take(more);
            if (n % 10 == 0) read = Read();
        }
        return read;
    }

    private DataReading[] Read() => _sensors.Sensors.Select(s => s.Read((long)(_now * Stopwatch.Frequency))).ToArray();

    [Test]
    public void A_board_that_sends_evenly_is_fit_to_use()
    {
        var read = Run(60);
        Assert.That(read.Select(r => r.Finding), Is.EqualTo(new[] { DataFinding.Even, DataFinding.InOrder, DataFinding.AtRate, DataFinding.Whole }));
        Assert.That(read.Select(r => r.Faulty), Is.All.False);
    }

    [Test]
    public void One_position_in_five_lost_on_the_way_is_a_fault_of_the_arrivals()
    {
        var read = Run(60, lost: n => n % 5 == 0);
        Assert.That(read[Positions].Finding, Is.EqualTo(DataFinding.Gaps));
        Assert.That(read[Positions].Faulty, Is.True);
        Assert.That(read[Rate].Faulty, Is.False, "the board itself sends often enough");
    }

    [Test]
    public void A_board_set_to_five_a_second_is_too_slow_for_a_tractor_at_ten()
    {
        var read = Run(60, every: 2);
        Assert.That(read[Rate].Finding, Is.EqualTo(DataFinding.Slow));
        Assert.That(read[Rate].Faulty, Is.True);
        Assert.That(read[Positions].Faulty, Is.False, "evenly all the same");
    }

    [Test]
    public void A_tractor_receiver_faster_than_the_board_asks_no_more_than_ten_of_it()
    {
        _tractorHz = 20;
        Assert.That(Run(60)[Rate].Finding, Is.EqualTo(DataFinding.AtRate));
    }

    [Test]
    public void Positions_that_come_a_second_time_by_another_link_are_a_fault_of_the_times()
    {
        // the copy of the sentence before, as the same board heard on cable and on Wi-Fi
        var read = Run(60, also: n => n % 50 == 0 ? Sentence(_now - 0.1) : n % 50 == 25 ? Sentence(_now) : null);
        Assert.That(read[Times].Finding, Is.EqualTo(DataFinding.OutOfOrder));
        Assert.That(read[Times].Faulty, Is.True);
        Assert.That(read[Positions].Faulty, Is.False);
    }

    [Test]
    public void Damaged_sentences_are_a_fault_and_explain_the_positions_missing()
    {
        var read = Run(60, lost: n => n % 5 == 0, also: n => n % 5 == 0 ? Sentence(_now, damaged: true) : null);
        Assert.That(read[Sentences].Finding, Is.EqualTo(DataFinding.Damaged));
        Assert.That(read[Sentences].Faulty, Is.True);
        Assert.That(_sensors.Sensors[Positions].ExplainedBy, Is.SameAs(_sensors.Sensors[Sentences]), "one message, from the one that knows why");
    }

    [Test]
    public void A_board_with_no_sky_yet_sends_nothing_damaged()
    {
        var read = Run(60, lost: _ => true, also: _ => Sentence(_now, withPosition: false));
        Assert.That(read.Select(r => r.Faulty), Is.All.False);
        Assert.That(_receiver.Refused, Is.GreaterThan(500), "no fix in them");
    }

    [Test]
    public void Another_board_not_followed_is_not_measured()
    {
        var read = Run(60, also: _ => null);
        for (int i = 0; i < 100; i++) { _now += 0.1; Take(Sentence(_now)); Take(Sentence(_now - 5), Other); Take(Sentence(_now, damaged: true), Other); }
        read = Read();
        Assert.That(read.Select(r => r.Faulty), Is.All.False);
    }

    [Test]
    public void The_port_closed_forgets_what_was_measured()
    {
        Assert.That(Run(60, lost: n => n % 5 == 0)[Positions].Faulty, Is.True);
        _sensors.Reset();
        Assert.That(Read().Select(r => (r.Finding, r.Faulty)), Is.All.EqualTo((DataFinding.NoData, false)));
    }

    [Test]
    public void Judging_a_sentence_allocates_nothing()
    {
        Run(20);
        AgOpenWeb.Models.GPS.ImplementGpsSentence.TryParse(Sentence(_now), out var fix);
        long stamp = (long)(_now * Stopwatch.Frequency);
        _sensors.Sentence(fix, false, stamp);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 1000; i++) _sensors.Sentence(fix, false, stamp + i);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}
