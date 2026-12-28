// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>How the frames write text: the same bytes as an array of each string gives, and nothing left behind for
/// each one. The App Info frame carries the last 200 log lines and is sent again at every line logged.</summary>
[TestFixture]
public class WireStringTests
{
    private static AppInfoDto AppInfo(params string[] messages) =>
        new("26.12", "abc1234", "pt", new[] { new AppLangDto("pt", "português (pt)") }, Array.Empty<AppDirDto>(),
            Array.Empty<AppHotkeyDto>(), messages.Select(m => new AppLogDto("12:34:56", 2, m)).ToArray(), "", "");

    [Test]
    public void Text_is_its_length_in_bytes_and_its_UTF8_bytes_whatever_its_length()
    {
        // Short, empty, accents and a character outside the BMP, and either side of the length kept on the stack
        // (170 characters) up to one longer than any log line.
        var messages = new[] { "", "Passagem 3R à direita, 12 °, 🚜", new string('é', 169), new string('é', 170),
            new string('a', 171), new string('€', 5000) };

        byte[] frame = WireCodec.EncodeAppInfo(AppInfo(messages));

        using var r = new BinaryReader(new MemoryStream(frame));
        string Read()
        {
            int length = r.ReadInt32();
            return new UTF8Encoding(false, true).GetString(r.ReadBytes(length));
        }
        Assert.That(r.ReadByte(), Is.EqualTo(WireCodec.AppInfo));
        Assert.That(new[] { Read(), Read(), Read() }, Is.EqualTo(new[] { "26.12", "abc1234", "pt" }));
        Assert.That(r.ReadInt32(), Is.EqualTo(1));
        Assert.That(new[] { Read(), Read() }, Is.EqualTo(new[] { "pt", "português (pt)" }));
        Assert.That(new[] { r.ReadInt32(), r.ReadInt32() }, Is.EqualTo(new[] { 0, 0 }), "directories, hotkeys");
        Assert.That(r.ReadInt32(), Is.EqualTo(messages.Length));
        foreach (string message in messages)
        {
            Assert.That(Read(), Is.EqualTo("12:34:56"));
            Assert.That(r.ReadInt32(), Is.EqualTo(2));
            Assert.That(Read(), Is.EqualTo(message));
        }
        Assert.That(new[] { Read(), Read() }, Is.EqualTo(new[] { "", "" }));
        Assert.That(Read(), Is.EqualTo(AppInfo(messages).Platform), "the host's system, the frame's tail");
        Assert.That(r.BaseStream.Position, Is.EqualTo(frame.Length), "nothing after the last text");
    }

    [Test]
    public void Two_hundred_log_lines_cost_the_frame_and_one_buffer_for_it()
    {
        var info = AppInfo(Enumerable.Range(0, 200).Select(i => "[YouTurn] Planner: a line of the log, number " + i).ToArray());
        long Cost()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            WireCodec.EncodeAppInfo(info);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Cost();
        int frame = WireCodec.EncodeAppInfo(info).Length;

        // The buffer the frame is written in, with a little room left over, and the frame itself. An array for each of
        // the 400 texts is some 22 KB more, and a buffer that doubles as it grows 16 KB.
        Assert.That(Cost(), Is.LessThan(2 * frame + 8 * 1024), $"a frame of {frame} bytes");
    }
}
