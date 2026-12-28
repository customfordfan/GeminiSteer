// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Services.Logging;
using NUnit.Framework;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Tests.Logging;

/// <summary>
/// The in-memory log keeps its Debug lines apart from the rest (fork only): in one ring of 2000 lines the Debug lines
/// pushed the rest out, and a tester's dumps reached back 19 to 35 minutes (3 Dec 2026).
/// </summary>
[TestFixture]
public class LogStoreTests
{
    private static LogEntry Line(LogLevel level, string message) =>
        new() { Timestamp = DateTime.Now, Level = level, Category = "Test", Message = message };

    [Test]
    public void Debug_lines_no_longer_push_the_others_out()
    {
        var store = new LogStore();
        store.Add(Line(LogLevel.Information, "[Guidance] Nudge right 20 cm"));
        store.Add(Line(LogLevel.Warning, "a warning"));
        for (int i = 0; i < LogStore.MaxEntries + 500; i++)
            store.Add(Line(LogLevel.Debug, "[YouTurn] Input built " + i));

        var all = store.GetSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(all, Has.Count.EqualTo(LogStore.MaxEntries + 2));
            Assert.That(all[0].Message, Is.EqualTo("[Guidance] Nudge right 20 cm"), "kept, and still first: oldest first");
            Assert.That(all[1].Message, Is.EqualTo("a warning"));
            Assert.That(all[2].Message, Is.EqualTo("[YouTurn] Input built 500"), "the last 2000 Debug lines");
            Assert.That(all[^1].Message, Is.EqualTo("[YouTurn] Input built " + (LogStore.MaxEntries + 499)));
        });
    }

    [Test]
    public void The_two_kinds_keep_the_order_they_came_in_and_each_its_own_last_lines()
    {
        var store = new LogStore();
        for (int i = 0; i < LogStore.MaxImportantEntries + 10; i++)
        {
            store.Add(Line(LogLevel.Information, "info " + i));
            if (i % 1000 == 0) store.Add(Line(LogLevel.Debug, "debug " + i));
        }

        var all = store.GetSnapshot();
        var last = store.GetLast(3);

        Assert.Multiple(() =>
        {
            Assert.That(all.Count(e => e.Level == LogLevel.Information), Is.EqualTo(LogStore.MaxImportantEntries));
            Assert.That(all.First(e => e.Level == LogLevel.Information).Message, Is.EqualTo("info 10"), "the oldest went first");
            Assert.That(all[0].Message, Is.EqualTo("debug 0"), "a Debug line older than every Information line kept comes first");
            int at = all.FindIndex(e => e.Message == "debug 5000");
            Assert.That(all[at - 1].Message, Is.EqualTo("info 5000"));
            Assert.That(all[at + 1].Message, Is.EqualTo("info 5001"));
            Assert.That(last.Select(e => e.Message), Is.EqualTo(new[] { "info 10007", "info 10008", "info 10009" }));
            Assert.That(store.GetLast(0), Is.Empty);
        });

        long before = store.Version;
        store.Clear();
        Assert.That(store.GetSnapshot(), Is.Empty);
        Assert.That(store.Version, Is.GreaterThan(before));
    }
}
