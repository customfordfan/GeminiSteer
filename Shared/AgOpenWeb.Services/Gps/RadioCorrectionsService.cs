// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Gps;

/// <summary>
/// Where the base of the corrections stands when they reach the receiver by radio (fork only). The app never sees those
/// corrections by itself: the radio is on the steer module, which hands them to its receiver. The module shares them with
/// the other boards on the tractor's network (renatorgr/Boards, the firmware's <c>zUdpNtrip.ino</c>: each whole RTCM
/// message as one datagram to the subnet's UDP <see cref="Port"/>, from that same port), and this reads the base's
/// position out of them, for the distance on the screen. It only listens: nothing is sent, passed on or changed, and no
/// steering or fix check goes by it.
/// <para><b>The port is open only while the positions come from a module on another address</b>
/// (<see cref="ModuleToHear"/>). UDP 2233 is where a receiver's own program listens (a bridge on this computer, another
/// guidance program): with the GPS on this computer, or none heard yet, the port is left to it. A port that can't be
/// opened is tried again every <see cref="RetrySeconds"/>, and there is no distance meanwhile.</para>
/// <para><b>Only that module is heard</b>: its own address, and its own port 2233. The app's own NTRIP corrections go to
/// the same port (from another one), and are not radio.</para>
/// <para><b>Thread.</b> The host loop owns the port and the module followed: <see cref="Look"/> runs there on its own 1 Hz
/// timer, started and stopped by the backend (<c>WebBackend.StartServices</c>, <c>StopServices</c>). The receive task
/// hands each datagram to <see cref="Take"/>, which reads the module and feeds the count of messages under
/// <c>_gate</c>, so nothing of the last module is counted once another is followed. <see cref="Base"/> is read by the web
/// server's threads, from that count (its own lock).</para>
/// </summary>
public sealed class RadioCorrectionsService : IDisposable
{
    /// <summary>The port the module shares its radio's corrections on, and sends them from.</summary>
    public const int Port = 2233;

    /// <summary>No whole message for this long, and the radio is not heard. A base sends its observations every second;
    /// its position may come only every 10 s, so that alone does not tell.</summary>
    public const double SilentSeconds = 15;

    /// <summary>How long a port that could not be opened is left before it is tried again.</summary>
    public const double RetrySeconds = 5;

    /// <summary>How often the host loop looks at where the positions come from.</summary>
    public static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);

    private readonly IUdpCommunicationService _udp;
    private readonly IUiDispatcher _host;
    private readonly IUiTimer _timer;
    private readonly ILogger<RadioCorrectionsService> _logger;
    private readonly IClock? _clock;
    private readonly RtcmStreamStats _stats;
    private readonly object _gate = new();
    private IPAddress? _module;                  // under _gate
    private Socket? _socket;                     // the host loop's, as what follows
    private CancellationTokenSource? _receiving;
    private long _triedAt;
    private bool _failed;
    private bool _heard;

    public RadioCorrectionsService(IUdpCommunicationService udp, IUiDispatcher host, IUiTimerFactory timers,
        ILogger<RadioCorrectionsService> logger, IClock? clock = null)
    {
        _udp = udp;
        _host = host;
        _logger = logger;
        _clock = clock;
        _stats = new RtcmStreamStats(clock);
        _timer = timers.Create();
        _timer.Interval = LookInterval;
        _timer.Tick += (_, _) => Look();
    }

    private IClock Time => _clock ?? Clock.Current;

    /// <summary>The port listened on, and the module's own. The tests take free ones (0, and theirs).</summary>
    internal int ListenPort { get; init; } = Port;
    internal int ModulePort { get; init; } = Port;

    /// <summary>The port open now; 0 with none.</summary>
    internal int OpenPort => (_socket?.LocalEndPoint as IPEndPoint)?.Port ?? 0;

    /// <summary>The port is open.</summary>
    public bool IsListening => _socket != null;

    /// <summary>The base the radio's corrections come from; null with the radio not heard in the last
    /// <see cref="SilentSeconds"/>, or before the base has said where it is.</summary>
    public RtcmBasePosition? Base
    {
        get
        {
            if (_stats.Messages == 0) return null;
            var stream = _stats.Snapshot();
            return IsHeard(stream) ? stream.Base : null;
        }
    }

    private static bool IsHeard(RtcmStreamSnapshot stream) => stream.Types.Any(t => t.SecondsSinceLast <= SilentSeconds);

    /// <summary>Start the 1 Hz look. Called once, on the host loop, by the backend.</summary>
    public void Start() => _timer.Start();

    /// <summary>Stop when the backend stops: the port is let go, and nothing is known of the base any more.</summary>
    public void Stop()
    {
        _timer.Stop();
        Close();
        Follow(null);
    }

    /// <summary>One look, on the host loop: the module to hear, the port open or let go for it, and the log told when
    /// the radio is first heard and when it goes silent. The tests drive it.</summary>
    public void Look()
    {
        OwnerThread.Assert(_host, "The radio corrections' port");
        var module = ModuleToHear();
        Follow(module);
        if (module == null) Close();
        else if (_socket == null) Open();

        bool heard = _stats.Messages > 0 && IsHeard(_stats.Snapshot());
        if (heard == _heard) return;
        _heard = heard;
        if (heard) _logger.LogInformation("Radio corrections: heard from the module at {Module}", module);
        else _logger.LogInformation("Radio corrections: not heard any more");
    }

    /// <summary>The module whose radio is listened for: where the position sentences come from, when that is another
    /// address than this computer's; null otherwise.</summary>
    internal IPAddress? ModuleToHear() =>
        _udp.GetGpsSourceAddress() is { } gps && !IPAddress.IsLoopback(gps)
        && !_udp.GetLocalIpAddresses().Contains(gps.ToString()) ? gps : null;

    // Another module, or none: what the last one's radio said is not this one's.
    private void Follow(IPAddress? module)
    {
        lock (_gate)
        {
            if (Equals(module, _module)) return;
            _module = module;
            _stats.Reset();
        }
    }

    private void Open()
    {
        long now = Time.GetTimestamp();
        if (_failed && Time.ElapsedSeconds(_triedAt, now) < RetrySeconds) return;
        _triedAt = now;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, ListenPort));
        }
        catch (SocketException ex)
        {   // another program has it: no distance by radio, and nothing else is missing
            socket.Dispose();
            if (!_failed) _logger.LogInformation("Radio corrections: UDP {Port} could not be opened: {Why}", ListenPort, ex.Message);
            _failed = true;
            return;
        }
        _failed = false;
        _socket = socket;
        _receiving = new CancellationTokenSource();
        var token = _receiving.Token;
        _ = Task.Run(() => ReceiveLoopAsync(socket, token));
    }

    private void Close()
    {
        _failed = false;
        if (_socket == null) return;
        _receiving!.Cancel();
        _receiving.Dispose();
        _receiving = null;
        _socket.Dispose();
        _socket = null;
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        var buffer = new byte[2048];   // an RTCM 3 message is at most 1029 bytes
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult got;
            try { got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {   // one datagram's (too long, on Windows), or the port's own: not asked again without a breath
                if (token.IsCancellationRequested) return;
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            Take(buffer.AsSpan(0, got.ReceivedBytes), got.RemoteEndPoint as IPEndPoint);
        }
    }

    /// <summary>One datagram, on the receive task. The tests hand theirs in.</summary>
    internal void Take(ReadOnlySpan<byte> datagram, IPEndPoint? from)
    {
        lock (_gate)
        {
            if (_module == null || from == null || from.Port != ModulePort || !from.Address.Equals(_module)) return;
            _stats.Feed(datagram);
        }
    }

    public void Dispose() => Stop();
}
