// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Services.Implement;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests;

/// <summary>A bug report's rows of the implement GPS (<see cref="ImplementGpsRecentRows"/>): five minutes at the most
/// fixes the receiver takes, aged by the monotonic clock and not by the time of day on the rows (Sourcery on fork #476).</summary>
[TestFixture]
public class ImplementGpsRecentRowsTests
{
    private const string Header = "tablet_utc,x";
    private static readonly long SpanMs = (long)ImplementGpsRecentRows.Span.TotalMilliseconds;

    // The rows under the header, in their order (Sourcery on fork #521: a count passes a report with rows repeated or
    // swapped).
    private static string[] Lines(string? csv)
    {
        Assert.That(csv, Is.Not.Null);
        var lines = csv!.TrimEnd('\n').Split('\n');
        Assert.That(lines[0], Is.EqualTo(Header));
        return lines[1..];
    }

    [Test]
    public void Five_minutes_at_the_receivers_most_fixes_a_second_are_all_kept()
    {
        var recent = new ImplementGpsRecentRows();
        int perSecond = ImplementGpsReceiver.MaxPerSecond;
        long ms = 1_000_000;
        int made = (int)(SpanMs / 1000) * perSecond;
        for (int i = 0; i < made; i++)
        {
            recent.Add(ms, "2026-12-03T18:00:00.000Z," + i);
            ms += 1000 / perSecond;
        }
        string? csv = recent.Csv(Header, ms - 1000 / perSecond);
        Assert.That(made, Is.EqualTo(15_000), "50 a second for five minutes");
        Assert.That(Lines(csv), Is.EqualTo(Enumerable.Range(0, made).Select(i => "2026-12-03T18:00:00.000Z," + i).ToArray()),
            "every row once, in the order made: kept to 6000 rows, a board sending 50 a second lost the first three minutes");
    }

    [Test]
    public void The_fixes_the_receiver_takes_across_its_one_second_windows_are_all_kept()
    {
        // The receiver counts its 50 a second in windows, each starting at the first fix a second after the last one
        // started, so five minutes of rows reach into 301 of them: the first window's first fix at its start and the
        // rest at its end, 299 windows of 50, and 50 at the start of the last window, 15,050 in all. Taken by the host
        // loop five times a second, each row is aged by its look. Kept to five minutes at 50 a second, the first 50
        // were let go while still in the window (Sourcery on fork #521).
        var recent = new ImplementGpsRecentRows();
        int perSecond = ImplementGpsReceiver.MaxPerSecond;
        const long start = 1_000_000;
        var arrivals = new List<long>();
        for (int w = 0; w <= 300; w++)
        for (int k = 0; k < perSecond; k++)
            arrivals.Add(start + w * 1000L + (w == 0 && k > 0 ? 950 + k : k));
        var made = new List<string>();
        int next = 0;
        long look = start;
        while (next < arrivals.Count)
        {
            look += 200;
            for (; next < arrivals.Count && arrivals[next] <= look; next++)
            {
                string row = "2026-12-03T18:00:00.000Z," + next;
                recent.Add(look, row);
                made.Add(row);
            }
        }
        Assert.Multiple(() =>
        {
            Assert.That(made, Has.Count.EqualTo(301 * perSecond));
            Assert.That(look - (start + 200), Is.LessThanOrEqualTo(SpanMs), "all made within the last five minutes");
            Assert.That(Lines(recent.Csv(Header, look)), Is.EqualTo(made.ToArray()), "every row kept, in order");
        });
    }

    [Test]
    public void The_rows_age_by_the_monotonic_clock_whatever_time_of_day_they_carry()
    {
        var recent = new ImplementGpsRecentRows();
        // the tablet's clock set an hour forward between two rows, and back again for the third: the time of day is
        // the rows' text only
        recent.Add(10_000, "2026-12-03T18:00:00.000Z,a");
        recent.Add(10_100, "2026-12-03T19:00:00.100Z,b");
        recent.Add(10_200, "2026-12-03T18:00:00.200Z,c");
        Assert.That(Lines(recent.Csv(Header, 10_300)),
            Is.EqualTo(new[] { "2026-12-03T18:00:00.000Z,a", "2026-12-03T19:00:00.100Z,b", "2026-12-03T18:00:00.200Z,c" }),
            "all three made within the last five minutes, in order");

        Assert.That(Lines(recent.Csv(Header, 10_000 + SpanMs + 50)),
            Is.EqualTo(new[] { "2026-12-03T19:00:00.100Z,b", "2026-12-03T18:00:00.200Z,c" }),
            "the first one out of the window by the clock, the hour forward on b's text left alone");
        recent.Add(10_200 + SpanMs + 1, "2026-12-03T18:05:00.201Z,d");
        Assert.Multiple(() =>
        {
            Assert.That(recent.Count, Is.EqualTo(1), "the older ones let go as a row is added");
            Assert.That(Lines(recent.Csv(Header, 10_200 + SpanMs + 1)), Is.EqualTo(new[] { "2026-12-03T18:05:00.201Z,d" }));
        });
    }

    [Test]
    public void No_rows_in_the_last_five_minutes_is_no_file()
    {
        var recent = new ImplementGpsRecentRows();
        Assert.That(recent.Csv(Header, 0), Is.Null, "nothing heard");
        recent.Add(0, "x,1");
        Assert.That(recent.Csv(Header, SpanMs + 1), Is.Null, "heard more than five minutes ago");
    }
}
