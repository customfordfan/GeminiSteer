// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Services.Gps;

namespace AgOpenWeb.Services.Network;

/// <summary>
/// Finds a module heard on two network links: a tablet cabled to the modules' router that has
/// also joined the router's Wi-Fi gets every broadcast once per link, the Wi-Fi copy late (the
/// router holds broadcasts for the Wi-Fi's beacon: 1.5 to 1.7 s late on a tester's). Taken as
/// news, a late position read as the tractor going back (a false reverse paused the steering) and
/// a late PGN 253 as the steer switch going off (a tester's Puma, 20 Nov 2026). It is an
/// installation fault: the app does not work with it. While a module is on two links nothing
/// from it is used, on either link, and the operator is told to disconnect one.
///
/// <para>Strict, because a detection stops the app: a module is on two links when it is heard on
/// two, on each at least <see cref="Repeats"/> datagrams in a row with no gap over
/// <see cref="GapMs"/>. One stray datagram, or a few, never is, and only what the app uses counts
/// (<see cref="IsModuleData"/>). It clears when no two links carry it, one of them quiet for
/// <see cref="GapMs"/>, and the module is taken again. Nothing is compared or kept per datagram:
/// one lookup, nothing allocated once a module is known.</para>
///
/// <para>One for all the sockets that say which link a datagram came in on (the module port and the
/// GPS ports), so a module held back on one port is held back on all of them. Their receive
/// callbacks and the host loop's <see cref="AddTo"/> take turns at the lock.</para>
/// </summary>
internal sealed class TwoLinkDetector
{
    /// <summary>Datagrams in a row on each link before a module is on two links.</summary>
    public const int Repeats = 10;

    /// <summary>A gap longer than this ends a run on a link; a link this quiet clears a detection.</summary>
    public const long GapMs = 1000;

    /// <summary>
    /// Modules followed (strangers broadcasting to the port come and go). A new one past this takes the
    /// place of the one quiet longest that was never on two links; with none, the new one is not
    /// followed. One found on two links is never forgotten: the list started again, a module held back
    /// was used at once, and so were floods of new addresses able to let it go (Sourcery on fork #328).
    /// </summary>
    public const int MaxSenders = 64;

    /// <summary>
    /// Links followed for one module. A third link heard keeps the runs of the first two: with two
    /// kept, it took the place of one and started its run again, so a module heard on three links
    /// at once was never found (Sourcery on fork #328).
    /// </summary>
    public const int MaxLinks = 4;

    public enum Change { None, Detected, Cleared }

    /// <summary>A module heard on two links since the start, for Network IO and the bug report.</summary>
    public readonly record struct ModuleOnTwoLinks(uint Sender, int LinkA, int LinkB, long NotUsed, long Times, bool Now);

    private struct Heard
    {
        public int Link;
        public long LastMs;
        public int Run;
    }

    private sealed class Sender
    {
        public readonly Heard[] On = new Heard[MaxLinks];
        /// <summary>The two links it was last found on (0 = never).</summary>
        public int LinkA, LinkB;
        public long LastMs;
        public bool OnTwo;
        public long NotUsed, Times;
    }

    private readonly Dictionary<uint, Sender> _senders = new();
    private readonly object _lock = new();

    /// <summary>
    /// What the app uses from a module: a PGN (0x80 0x81 and the bytes after, six at least) or GPS text.
    /// Anything else on the port (a stranger broadcasting to it) is not used anyway, and never
    /// finds a module on two links: it stopped AutoSteer and the sections (Sourcery on fork #328).
    /// </summary>
    public static bool IsModuleData(ReadOnlySpan<byte> datagram) =>
        (datagram.Length >= 6 && datagram[0] == PgnMessage.HEADER1 && datagram[1] == PgnMessage.HEADER2)
        || NmeaLineSplitter.IsTextDatagram(datagram);

    /// <summary>
    /// <see cref="Take(uint, int, long, out Change)"/> for <paramref name="datagram"/>: one the app does
    /// not use (<see cref="IsModuleData"/>) is neither counted nor held back.
    /// </summary>
    public bool Take(uint sender, int link, ReadOnlySpan<byte> datagram, long nowMs, out Change change)
    {
        change = Change.None;
        return !IsModuleData(datagram) || Take(sender, link, nowMs, out change);
    }

    /// <summary>
    /// Whether to use a datagram from <paramref name="sender"/> that came in on <paramref name="link"/>
    /// (the local network interface's index): false while the module is on two links.
    /// </summary>
    /// <param name="nowMs">A monotonic time in milliseconds.</param>
    /// <param name="change">The module was found on two links with this datagram, or is no longer.</param>
    public bool Take(uint sender, int link, long nowMs, out Change change)
    {
        change = Change.None;
        lock (_lock)
        {
            if (!_senders.TryGetValue(sender, out var s))
            {
                if (_senders.Count >= MaxSenders && !ForgetOne()) return true;
                s = new Sender();
                _senders[sender] = s;
            }
            s.LastMs = nowMs;

            // A run of datagrams goes up to Repeats and stays there: an int counted on for ever
            // turns negative after 2^31 datagrams (248 days at 100 a second; Sourcery on fork #328).
            ref Heard h = ref Slot(s, link);
            h.Run = h.Link == link && h.Run > 0 && nowMs - h.LastMs <= GapMs ? Math.Min(h.Run + 1, Repeats) : 1;
            h.Link = link;
            h.LastMs = nowMs;

            bool onTwo = OnTwo(s, nowMs);
            if (onTwo != s.OnTwo)
            {
                s.OnTwo = onTwo;
                change = onTwo ? Change.Detected : Change.Cleared;
                if (onTwo) s.Times++;
            }
            if (!onTwo) return true;
            s.NotUsed++;
            return false;
        }
    }

    // The link's own record, else an empty one, else the one quiet longest (a fifth link).
    private static ref Heard Slot(Sender s, int link)
    {
        int free = -1, quiet = -1;
        for (int i = 0; i < MaxLinks; i++)
        {
            if (s.On[i].Link == link) return ref s.On[i];
            if (s.On[i].Link == 0) { if (free < 0) free = i; }
            else if (quiet < 0 || s.On[i].LastMs < s.On[quiet].LastMs) quiet = i;
        }
        return ref s.On[free >= 0 ? free : quiet];
    }

    // The place of the sender quiet longest that was never on two links, for a new one.
    private bool ForgetOne()
    {
        uint quietest = 0;
        Sender? q = null;
        foreach (var (ip, s) in _senders)
            if (s.Times == 0 && (q == null || s.LastMs < q.LastMs)) { quietest = ip; q = s; }
        return q != null && _senders.Remove(quietest);
    }

    // Two links carry it now; they are kept as the two it is on.
    private static bool OnTwo(Sender s, long nowMs)
    {
        int first = 0;
        foreach (ref readonly var h in s.On.AsSpan())
        {
            if (!Carries(h, nowMs)) continue;
            if (first == 0) { first = h.Link; continue; }
            s.LinkA = first;
            s.LinkB = h.Link;
            return true;
        }
        return false;
    }

    private static bool Carries(in Heard h, long nowMs) => h.Link != 0 && h.Run >= Repeats && nowMs - h.LastMs <= GapMs;

    /// <summary>The two links a module was last found on (0 = never).</summary>
    public (int A, int B) Links(uint sender)
    {
        lock (_lock)
            return _senders.TryGetValue(sender, out var s) ? (s.LinkA, s.LinkB) : (0, 0);
    }

    /// <summary>The run of datagrams in a row on a link, for the tests (0 = not followed).</summary>
    internal int RunOn(uint sender, int link)
    {
        lock (_lock)
        {
            if (!_senders.TryGetValue(sender, out var s)) return 0;
            foreach (var h in s.On) if (h.Link == link) return h.Run;
            return 0;
        }
    }

    /// <summary>Adds each module found on two links since the start. Allocates nothing when there is none.</summary>
    public void AddTo(List<ModuleOnTwoLinks> list, long nowMs)
    {
        lock (_lock)
            foreach (var (ip, s) in _senders)
                if (s.Times > 0)
                    list.Add(new ModuleOnTwoLinks(ip, s.LinkA, s.LinkB, s.NotUsed, s.Times, OnTwo(s, nowMs)));
    }

    /// <summary>Whether any module was found on two links since the start.</summary>
    public bool Any()
    {
        lock (_lock)
            foreach (var s in _senders.Values)
                if (s.Times > 0) return true;
        return false;
    }
}
