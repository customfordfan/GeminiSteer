// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// Listens on UDP <see cref="Port"/> for the GPS on a trailed implement (fork only): an AiO board in its "Implement" role
/// sends its <c>$PANDA</c> / <c>$PAOGI</c> there and nothing to the modules' 9999, so the app's steering never hears it.
/// The fixes wait in a queue for the host loop (<see cref="TryTake"/>); nothing here touches the app's state.
/// <para>The sentences carry no signature (nothing in this protocol does), so anything on the tractor's network can
/// send them. What is kept out here: a second sender while the first is heard (two boards left in the Implement role
/// would be drawn as one implement jumping between two places), the same fix a second time (a datagram that came by
/// two links), and more fixes a second than any receiver sends (a flood would fill the file and keep the host loop
/// busy). Each is counted, for Network IO.</para>
/// <para>The board's WORK input does not go by the queue: it is kept here as the sender followed last said it
/// (<see cref="WorkInputAt"/>), also from a sentence with no position in it. The board sends its sentences with its
/// receiver seeing no satellites (no antenna on a bench, the sky lost in the field), and whether the implement is in
/// work or lifted does not depend on where it is.</para>
/// </summary>
public sealed class ImplementGpsReceiver : IDisposable
{
    /// <summary>The port the board sends to (renatorgr/Boards, the firmware's <c>zImplement.ino</c>).</summary>
    public const int Port = 9990;
    internal const int MaxQueued = 100;   // 10 s at 10 Hz; the host loop takes them at every fix
    /// <summary>The sender followed is kept this long after its last fix; then the next one heard is followed.</summary>
    public const long SenderHoldMs = 5000;
    /// <summary>More fixes than this in a second are not taken (receivers send 10, at most 20).</summary>
    public const int MaxPerSecond = 50;

    /// <summary>The most fixes taken in a second: <see cref="MaxPerSecond"/> for a board on the network. The app's
    /// simulator at the time-lapse's 10x sends 100 a second and is trusted (fork only).</summary>
    public int RateLimit { get; init; } = MaxPerSecond;

    private readonly ConcurrentQueue<(ImplementGpsFix Fix, long ArrivedMs, string? From, long Number)> _queue = new();
    private long _queued;   // the fixes queued so far: the number of the last one
    // held while a fix is numbered and queued, and while Queued is read: a mark never counts a fix not queued yet
    private readonly object _queueGate = new();
    private readonly CancellationTokenSource _stop = new();
    private Socket? _socket;
    private long _datagrams, _sentences, _refused, _repeated, _fromOthers, _lost, _otherMs;
    private volatile string? _sender;
    private volatile string? _otherSender;
    private volatile string? _error;
    private volatile string? _lastType;
    // the WORK input on the last sentence of the sender followed, with when: its arrival (ms) * 4 + the input, one
    // value so the host loop never reads the input of one sentence with the time of another; -1 none yet
    private long _work = -1;
    // the receiver's time on the sentence that input was taken from (hundredths of a second; -1 none), and when that
    // sentence was heard (ms): Take only
    private int _workTimeCs = -1;
    private long _workTimedMs;
    // read and written by Take only (the receive loop, one thread)
    private IPAddress? _followed;
    private long _followedMs;          // its last sentence, with a position or without
    private bool _followedGavePosition;
    private long _followedPositionMs;  // its last sentence with a position
    private int _lastTimeCs = -1;
    private double _lastLat, _lastLon;
    private bool _lastPaogi;
    private long _windowMs;
    private int _windowCount;

    /// <summary>Opens the port and starts listening. False (and <see cref="Error"/>) when it can't be opened.</summary>
    public bool Start()
    {
        try
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // no ReuseAddress: another program on the port is said ("could not be opened"), not shared
            s.Bind(new IPEndPoint(IPAddress.Any, Port));
            _socket = s;
            _ = Task.Run(() => ReceiveLoopAsync(s, _stop.Token));
            _error = null;
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            _error = $"UDP {Port} could not be opened: {ex.Message}";
            return false;
        }
    }

    private async Task ReceiveLoopAsync(Socket s, CancellationToken token)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult got;
            try { got = await s.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }   // a port unreachable from a send of ours on Windows
            Interlocked.Increment(ref _datagrams);
            Take(buffer.AsSpan(0, got.ReceivedBytes), Environment.TickCount64, (got.RemoteEndPoint as IPEndPoint)?.Address);
        }
    }

    /// <summary>Each fix kept, as it is heard, on the receiver's thread (the steering for the implement's link, which
    /// only queues it: <c>ImplementSteerLink.Heard</c>). Fork only, phase 8 of the passive implement steering plan.</summary>
    public Action<ImplementGpsFix>? Heard { get; set; }

    /// <summary>What judges the data as it comes, whatever is done with it (null: a receiver not judged, the simulator's
    /// implement's).</summary>
    public ImplementGpsSensors? Sensors { get; init; }

    /// <summary>One datagram: one sentence, or several, each on its own line. <paramref name="from"/> is who sent it
    /// (null: not looked at). <paramref name="timestamp"/> is when it came on the data quality sensors' clock
    /// (<see cref="Stopwatch.GetTimestamp"/>; null: now). <paramref name="simulatorCs"/> is the simulator's clock (its
    /// sentences carry no time): only the queued fix gets it, to be put beside the tractor's of the same step; the
    /// steering for the implement times the simulator by itself. Public for tests.</summary>
    public void Take(ReadOnlySpan<byte> datagram, long nowMs, IPAddress? from = null, long? timestamp = null,
        int simulatorCs = -1)
    {
        long stamp = timestamp ?? Stopwatch.GetTimestamp();
        while (datagram.Length > 0)
        {
            int nl = datagram.IndexOf((byte)'\n');
            var line = nl < 0 ? datagram : datagram[..nl];
            datagram = nl < 0 ? ReadOnlySpan<byte>.Empty : datagram[(nl + 1)..];
            if (line.Length < 2) continue;
            Interlocked.Increment(ref _sentences);
            if (!ImplementGpsSentence.TryParse(line, out var fix, out var workWithNoPosition, out int timeCs))
            {
                Interlocked.Increment(ref _refused);
                // the board's own sentence with no position: nothing to draw, and its WORK input is read all the same
                if (workWithNoPosition is { } w)
                {
                    if (Follows(from, nowMs, position: false)) KeepWork(w, timeCs, nowMs);
                }
                else if (from == null || from.Equals(_followed)) Sensors?.Refused(line, stamp);
                continue;
            }
            if (!Follows(from, nowMs, position: true))
            {
                _otherSender = from!.ToString();
                Interlocked.Exchange(ref _otherMs, nowMs);
                Interlocked.Increment(ref _fromOthers);
                continue;
            }
            KeepWork(fix.WorkInput, fix.TimeCentiseconds, nowMs);
            // the same fix again (the datagram came by two links)
            bool again = fix.TimeCentiseconds >= 0 && fix.TimeCentiseconds == _lastTimeCs && fix.IsPaogi == _lastPaogi
                && fix.Latitude == _lastLat && fix.Longitude == _lastLon;
            Sensors?.Sentence(fix, again, stamp);
            if (again)
            {
                Interlocked.Increment(ref _repeated);
                continue;
            }
            _lastTimeCs = fix.TimeCentiseconds; _lastPaogi = fix.IsPaogi; _lastLat = fix.Latitude; _lastLon = fix.Longitude;
            if (nowMs - _windowMs >= 1000 || nowMs < _windowMs) { _windowMs = nowMs; _windowCount = 0; }
            if (++_windowCount > RateLimit)
            {
                Interlocked.Increment(ref _lost);
                continue;
            }
            _lastType = fix.IsPaogi ? "PAOGI" : "PANDA";
            Heard?.Invoke(fix);   // the steering for the implement takes it as it comes (fork only, phase 8)
            if (fix.TimeCentiseconds < 0 && simulatorCs >= 0) fix = fix with { TimeCentiseconds = simulatorCs };
            // the sender followed when it came, and its place in the order queued: numbered and queued in one step, so
            // a press's mark (Queued) counts only fixes already in the queue (Sourcery on fork #651)
            lock (_queueGate) _queue.Enqueue((fix, nowMs, from == null ? null : _sender, ++_queued));
            // the host loop did not take them for 10 s: the oldest go, counted
            while (_queue.Count > MaxQueued && _queue.TryDequeue(out _)) Interlocked.Increment(ref _lost);
        }
    }

    // One sender at a time: the first heard, until it is silent for SenderHoldMs. A sender that gives no positions (a
    // board whose receiver has no sky) gives way at once to one that does, so a second board with no antenna never
    // hides the implement; a sentence with no position never takes the place of a sender that is heard.
    private bool Follows(IPAddress? from, long nowMs, bool position)
    {
        if (from == null) return true;   // not looked at (tests)
        bool heard = _followed != null && nowMs - _followedMs <= SenderHoldMs;
        bool givesPositions = heard && _followedGavePosition && nowMs - _followedPositionMs <= SenderHoldMs;
        if (!heard || (position && !givesPositions && !from.Equals(_followed)))
        {
            if (!from.Equals(_followed)) _workTimeCs = -1;   // another board's clock: its sentences are not compared
            _followed = from;
            _followedGavePosition = false;
        }
        if (!from.Equals(_followed)) return false;
        _followedMs = nowMs;
        if (position) { _followedGavePosition = true; _followedPositionMs = nowMs; }
        _sender = from.ToString();
        return true;
    }

    // A copy that came late (the datagram heard by a second network link, up to 2 s after it): the receiver's time on it
    // is older than on the sentence the input was taken from, and what it says is what the implement did a moment ago.
    // It is not taken, or the sections would go off and on again at each lowering and lifting. A time more than
    // LateCopyCs back is not a copy (a receiver that set its clock) and is taken. A sentence with no time can't be told
    // by its time: within LateCopyMs of one with a time it is a late copy of one sent before the receiver had its time,
    // and is not taken; later it is (a receiver with no sky since it started sends no time at all), and the next
    // sentence with a time is then not compared with the time before it.
    private void KeepWork(ImplementWorkInput input, int timeCs, long nowMs)
    {
        if (timeCs >= 0)
        {
            if (_workTimeCs >= 0)
            {
                int back = (_workTimeCs - timeCs + DayCs) % DayCs;   // across midnight too
                if (back > 0 && back <= LateCopyCs) return;
            }
            _workTimeCs = timeCs;
            _workTimedMs = nowMs;
        }
        else
        {
            if (_workTimeCs >= 0 && nowMs - _workTimedMs <= LateCopyMs) return;
            _workTimeCs = -1;
        }
        Interlocked.Exchange(ref _work, nowMs * 4 + (long)input);
    }

    private const int DayCs = 24 * 360000;
    private const int LateCopyCs = 1000;   // 10 s: the late copies measured came 1.5-1.7 s after
    /// <summary>A sentence with no time is not taken for the WORK input this long (ms) after one with a time: a late
    /// copy (the copies measured came 1.5-1.7 s after their sentence).</summary>
    public const long LateCopyMs = 3000;

    /// <summary>The board's WORK input as the sender followed last said it, with a position or without one; Unknown
    /// when its firmware does not send it, and once nothing was heard from it for <paramref name="silentMs"/>.</summary>
    public ImplementWorkInput WorkInputAt(long nowMs, long silentMs)
    {
        long w = Interlocked.Read(ref _work);
        return w >= 0 && nowMs - w / 4 <= silentMs ? (ImplementWorkInput)(w % 4) : ImplementWorkInput.Unknown;
    }

    /// <summary>The next fix heard, with when (<see cref="Environment.TickCount64"/>).</summary>
    public bool TryTake(out ImplementGpsFix fix, out long arrivedMs) => TryTake(out fix, out arrivedMs, out _);

    /// <summary>The next fix heard, with when and from whom (the address followed when it came; null: not looked at).
    /// The sender of each fix, not <see cref="Sender"/> now: a queue taken late may hold two boards' fixes.</summary>
    public bool TryTake(out ImplementGpsFix fix, out long arrivedMs, out string? from) => TryTake(out fix, out arrivedMs, out from, out _);

    /// <summary>As above, with the fix's number in the order the fixes were queued (from 1; <see cref="Queued"/>).</summary>
    public bool TryTake(out ImplementGpsFix fix, out long arrivedMs, out string? from, out long number)
    {
        if (_queue.TryDequeue(out var item))
        {
            fix = item.Fix; arrivedMs = item.ArrivedMs; from = item.From; number = item.Number;
            return true;
        }
        fix = default; arrivedMs = 0; from = null; number = 0; return false;
    }

    /// <summary>The number of the last fix queued (0: none yet). A fix whose number is higher was queued after this was
    /// read, whatever time it carries: the roll zero by turning round marks each press with it (Sourcery on fork #651:
    /// a fix heard in the press's own millisecond and queued before it read as one of the way's).</summary>
    public long Queued
    {
        get { lock (_queueGate) return _queued; }
    }

    /// <summary>Datagrams received.</summary>
    public long Datagrams => Interlocked.Read(ref _datagrams);
    /// <summary>Lines in them.</summary>
    public long Sentences => Interlocked.Read(ref _sentences);
    /// <summary>Lines that were not a <c>$PANDA</c> / <c>$PAOGI</c> with a right checksum and a position.</summary>
    public long Refused => Interlocked.Read(ref _refused);
    /// <summary>Fixes that came a second time and were taken once.</summary>
    public long Repeated => Interlocked.Read(ref _repeated);
    /// <summary>Fixes from another address while the sender followed was heard.</summary>
    public long FromOthers => Interlocked.Read(ref _fromOthers);
    /// <summary>That other address, while it is still sending (its last fix within <see cref="SenderHoldMs"/>); else null.</summary>
    public string? OtherSenderAt(long nowMs)
        => _otherSender is { } o && nowMs - Interlocked.Read(ref _otherMs) <= SenderHoldMs ? o : null;
    /// <summary>Fixes not taken: more than <see cref="MaxPerSecond"/> a second, or the host loop left them 10 s.</summary>
    public long Lost => Interlocked.Read(ref _lost);
    /// <summary>The address followed: where the last sentence taken came from, with a position or without one.</summary>
    public string? Sender => _sender;
    /// <summary>Why the port is not open; null when it is.</summary>
    public string? Error => _error;
    /// <summary>PANDA or PAOGI, the last sentence read.</summary>
    public string? LastType => _lastType;

    public void Dispose()
    {
        _stop.Cancel();
        try { _socket?.Dispose(); } catch (ObjectDisposedException) { }
        _socket = null;
    }
}
