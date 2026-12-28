// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Net;
using System.Net.Sockets;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The base of corrections that come by radio (fork only; asked by a farmer with a radio base of his own, 24 Dec 2026):
/// read out of what the steer module shares on UDP 2233, from that module only, and the port open only while the
/// positions come from a module on another address.
/// </summary>
[TestFixture]
public class RadioCorrectionsServiceTests
{
    // The RTCM standard's own 1005 (station 2003), and a message of observations' number (1077) with nothing in it.
    private static readonly byte[] Position = Convert.FromHexString("D300133ED7D30202980EDEEF34B4BD62AC0941986F33360B98");
    private static readonly byte[] Observations = Whole(0x43, 0x50, 0, 0);

    private static readonly IPAddress Module = IPAddress.Parse("192.168.5.126"), Own = IPAddress.Parse("192.168.5.10");

    private IUdpCommunicationService _udp = null!;
    private IUiTimer _timer = null!;
    private TestClock _clock = null!;
    private RadioCorrectionsService _radio = null!;

    [SetUp]
    public void SetUp()
    {
        _udp = Substitute.For<IUdpCommunicationService>();
        _udp.GetLocalIpAddresses().Returns(new[] { Own.ToString() });
        _clock = new TestClock();
        _timer = Substitute.For<IUiTimer>();
        _radio = Radio(0);   // a free port, so nothing on this computer is in the way
    }

    [TearDown] public void TearDown() => _radio.Dispose();

    private RadioCorrectionsService Radio(int port, int modulePort = RadioCorrectionsService.Port)
    {
        var timers = Substitute.For<IUiTimerFactory>();
        timers.Create().Returns(_timer);
        return new RadioCorrectionsService(_udp, new InlineUiDispatcher(), timers,
            NullLogger<RadioCorrectionsService>.Instance, _clock) { ListenPort = port, ModulePort = modulePort };
    }

    private void GpsFrom(IPAddress? address)
    {
        _udp.GetGpsSourceAddress(Arg.Any<double>()).Returns(address);
        _radio.Look();
    }

    private void Hear(byte[] message, IPAddress? from = null, int port = RadioCorrectionsService.Port) =>
        _radio.Take(message, new IPEndPoint(from ?? Module, port));

    private static byte[] Whole(params byte[] payload)
    {
        var message = new byte[payload.Length + RtcmFramer.Overhead];
        (message[0], message[2]) = (0xD3, (byte)payload.Length);
        payload.CopyTo(message, 3);
        uint crc = RtcmFramer.Crc24Q(message.AsSpan(0, message.Length - 3));
        (message[^3], message[^2], message[^1]) = ((byte)(crc >> 16), (byte)(crc >> 8), (byte)crc);
        return message;
    }

    [Test]
    public void The_base_is_known_from_what_the_module_shares_until_its_radio_goes_silent()
    {
        GpsFrom(Module);
        Assert.That(_radio.Base, Is.Null, "nothing heard yet");
        Hear(Observations);
        Assert.That(_radio.Base, Is.Null, "the base has not said where it is");

        Hear(Position);
        Assert.That(_radio.Base?.StationId, Is.EqualTo(2003));

        for (int s = 0; s < 60; s++) { _clock.AdvanceSeconds(1); Hear(Observations); }
        Assert.That(_radio.Base?.StationId, Is.EqualTo(2003), "its position comes less often than the rest");

        _clock.AdvanceSeconds(RadioCorrectionsService.SilentSeconds + 1);
        Assert.That(_radio.Base, Is.Null, "silent: the base switched off, or too far");
        Hear(Observations);
        Assert.That(_radio.Base?.StationId, Is.EqualTo(2003), "heard again: the base has not moved");
    }

    [Test]
    public void Only_the_module_the_positions_come_from_is_heard_and_only_from_its_own_2233()
    {
        Hear(Position);
        Assert.That(_radio.Base, Is.Null, "no module followed yet");

        GpsFrom(Module);
        Hear(Position, IPAddress.Parse("192.168.5.127"));
        Assert.That(_radio.Base, Is.Null, "somebody else on the network");
        Hear(Position, Own, 51234);
        Assert.That(_radio.Base, Is.Null, "the app's own NTRIP corrections, on their way to the module");
        Hear(Position, port: 9999);
        Assert.That(_radio.Base, Is.Null, "the module, from another port");
        _radio.Take(Position, null);
        Assert.That(_radio.Base, Is.Null, "a sender that is not known");

        Hear(Position);
        Assert.That(_radio.Base, Is.Not.Null);
    }

    [Test]
    public void A_damaged_message_says_nothing_of_the_base()
    {
        GpsFrom(Module);
        byte[] damaged = (byte[])Position.Clone();
        damaged[10] ^= 1;
        Hear(damaged);
        Assert.That(_radio.Base, Is.Null);
    }

    [Test]
    public void A_datagram_that_comes_to_the_port_is_heard()
    {
        // The module is played from this computer's own network address, which the stand-in does not own up to.
        IPAddress here;
        using var module = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9));   // sends nothing: only asks which address
            here = ((IPEndPoint)route.LocalEndPoint!).Address;
            module.Bind(new IPEndPoint(here, 0));
        }
        catch (SocketException) { Assert.Ignore("this computer has no network address"); return; }
        _radio = Radio(0, ((IPEndPoint)module.LocalEndPoint!).Port);
        GpsFrom(here);

        module.SendTo(Position, new IPEndPoint(here, _radio.OpenPort));
        Assert.That(() => _radio.Base?.StationId, Is.EqualTo(2003).After(5_000, 20));
    }

    [Test]
    public void Another_module_or_no_GPS_at_all_forgets_the_base()
    {
        GpsFrom(Module);
        Hear(Position);
        GpsFrom(IPAddress.Parse("192.168.5.120"));
        Assert.That(_radio.Base, Is.Null, "another module: its own radio, or none");
        Hear(Position);
        Assert.That(_radio.Base, Is.Null, "the last one is not followed any more");

        GpsFrom(Module);
        Hear(Position);
        Assert.That(_radio.Base, Is.Not.Null);
        GpsFrom(null);
        Assert.That(_radio.Base, Is.Null);
        Assert.That(_radio.IsListening, Is.False);
    }

    [Test]
    public void The_port_is_open_only_while_the_positions_come_from_another_address()
    {
        GpsFrom(null);
        Assert.That(_radio.IsListening, Is.False, "no GPS heard: a bridge on this computer may be on its way");
        GpsFrom(IPAddress.Loopback);
        Assert.That(_radio.IsListening, Is.False, "the GPS on this computer");
        GpsFrom(Own);
        Assert.That(_radio.IsListening, Is.False, "the GPS on this computer, by its network address");
        GpsFrom(Module);
        Assert.That(_radio.IsListening, Is.True);
        GpsFrom(IPAddress.Loopback);
        Assert.That(_radio.IsListening, Is.False, "let go for the bridge");
    }

    [Test]
    public void A_port_another_program_holds_is_tried_again_and_never_taken_from_it()
    {
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Any, 0));
        _radio = Radio(((IPEndPoint)other.LocalEndPoint!).Port);

        GpsFrom(Module);
        Assert.That(_radio.IsListening, Is.False);
        other.Dispose();
        _radio.Look();
        Assert.That(_radio.IsListening, Is.False, "not tried at every look");
        _clock.AdvanceSeconds(RadioCorrectionsService.RetrySeconds);
        _radio.Look();
        Assert.That(_radio.IsListening, Is.True);
    }

    [Test]
    public void The_stop_lets_the_port_go_and_forgets_the_base()
    {
        _radio.Start();
        _timer.Received(1).Start();
        GpsFrom(Module);
        Hear(Position);

        _radio.Stop();
        _timer.Received(1).Stop();
        Assert.That(_radio.IsListening, Is.False);
        Assert.That(_radio.Base, Is.Null);
        Hear(Position);
        Assert.That(_radio.Base, Is.Null, "a datagram still on its way");
    }
}
