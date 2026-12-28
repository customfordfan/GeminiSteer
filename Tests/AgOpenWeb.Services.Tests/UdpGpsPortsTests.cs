// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The app listens on Ace's GPS1 (2211) and GPS2 (2222) ports as well as the module port,
/// and a datagram on one of them reaches the parser tagged with its source.
/// </summary>
[TestFixture]
[NonParallelizable] // real sockets on fixed ports
public class UdpGpsPortsTests
{
    private static string Panda()
    {
        const string body = "PANDA,162255.50,3924.90,N,00731.80,W,4,12,0.7,341.9,1.2,4.8,2217,31,-12,0.5";
        byte checksum = 0;
        foreach (char c in body) checksum ^= (byte)c;
        return $"${body}*{checksum:X2}\r\n";
    }

    private sealed class Loopback : ILocalNetworkInfoProvider
    {
        public IReadOnlyList<LocalNetworkAddress> GetIPv4Addresses() =>
            new[] { new LocalNetworkAddress(IPAddress.Loopback, 8, "lo0") };
    }

    /// <summary>What a scenario harness gives the service: no network, only this computer's own programs.</summary>
    private sealed class HarnessNetwork : ILocalNetworkInfoProvider
    {
        public IReadOnlyList<LocalNetworkAddress> GetIPv4Addresses() => Array.Empty<LocalNetworkAddress>();
        public bool LoopbackOnly => true;
    }

    /// <summary>
    /// A board left on near the harness computer sent its positions into a night's jobs (23 Dec 2026: the
    /// field jobs did 0 to 6 %). In a harness the ports are open on 127.0.0.1 alone; the app hears every
    /// address of the computer. 127.0.0.2 stands for the computer's address on the network here.
    /// </summary>
    [TestCase(UdpCommunicationService.ModulePort, true)]
    [TestCase(UdpCommunicationService.Gps1Port, true)]
    [TestCase(UdpCommunicationService.Gps2Port, true)]
    [TestCase(UdpCommunicationService.ModulePort, false)]
    [TestCase(UdpCommunicationService.Gps1Port, false)]
    [TestCase(UdpCommunicationService.Gps2Port, false)]
    public async Task A_harness_does_not_hear_the_network_and_the_app_does(int port, bool harness)
    {
        if (OperatingSystem.IsMacOS()) Assert.Ignore("macOS has no 127.0.0.2");
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch (SocketException)
        {
            Assert.Ignore($"port {port} is held by another process on this machine");
        }

        var udp = new UdpCommunicationService(harness ? new HarnessNetwork() : new Loopback());
        int fromNetwork = 0, fromHere = 0;
        udp.DataReceived += (_, e) =>
        {
            if (Encoding.ASCII.GetString(e.Data).StartsWith("$NET")) Interlocked.Increment(ref fromNetwork);
            else Interlocked.Increment(ref fromHere);
        };
        await udp.StartAsync();
        try
        {
            using var sender = new UdpClient();
            byte[] network = Encoding.ASCII.GetBytes("$NET\r\n"), here = Encoding.ASCII.GetBytes("$HERE\r\n");
            // The network's goes first each time, so once the other is heard it has had its chance.
            for (int attempt = 0; attempt < 40 && Volatile.Read(ref fromHere) < 3; attempt++)
            {
                try { sender.Send(network, network.Length, new IPEndPoint(IPAddress.Parse("127.0.0.2"), port)); }
                catch (SocketException) { /* Windows says nobody listens there: right, in a harness */ }
                sender.Send(here, here.Length, new IPEndPoint(IPAddress.Loopback, port));
                await Task.Delay(50);
            }

            Assert.That(fromHere, Is.GreaterThanOrEqualTo(3), "the harness's own modules are heard");
            Assert.That(fromNetwork, harness ? Is.Zero : Is.GreaterThan(0));
        }
        finally
        {
            await udp.StopAsync();
            udp.Dispose();
        }
    }

    /// <summary>Every harness that says it has no network must not hear it either.</summary>
    [Test]
    public void Every_scenario_harness_hears_this_computer_only()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "the solution's folder");

        var harnesses = Directory.GetDirectories(Path.Combine(dir!.FullName, "Tests"), "*Scenarios.Tests");
        Assert.That(harnesses, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (string harness in harnesses)
            {
                var networks = Directory.GetFiles(harness, "*.cs").Select(File.ReadAllText)
                    .Where(text => text.Contains(": ILocalNetworkInfoProvider")).ToArray();
                Assert.That(networks, Has.Length.EqualTo(1), Path.GetFileName(harness));
                Assert.That(networks, Has.All.Contains("bool LoopbackOnly => true;"), Path.GetFileName(harness));
            }
        });
    }

    /// <summary>A receiver that prints only Unicore '#' logs (a UM981) is a GPS source too.</summary>
    [Test]
    public async Task A_hash_log_marks_the_GPS_source_address()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Any, UdpCommunicationService.ModulePort));
        }
        catch (SocketException)
        {
            Assert.Ignore("port 9999 is held by another process on this machine");
        }

        var udp = new UdpCommunicationService(new Loopback());
        await udp.StartAsync();
        try
        {
            const string body = "#INSPVAXA,COM3,0,80.0,FINE,2439,503918.400,0,424572,0;INS_ALIGNING,NONE,0.0,0.0,-17.0,17.0,0.0,0.0,0.0,0.0,0.0,0.0,0,0,0,0,0,0,0,0,0,0,0";
            var line = Encoding.ASCII.GetBytes(body + "*" + AgOpenWeb.Services.Gps.UnicoreCrc32.Compute(Encoding.ASCII.GetBytes(body[1..])).ToString("x8") + "\r\n");
            using var sender = new UdpClient();
            IPAddress? source = null;
            for (int attempt = 0; attempt < 20 && source == null; attempt++)
            {
                sender.Send(line, line.Length, new IPEndPoint(IPAddress.Loopback, UdpCommunicationService.ModulePort));
                for (int wait = 0; wait < 20 && source == null; wait++) { await Task.Delay(25); source = udp.GetGpsSourceAddress(); }
            }
            Assert.That(source, Is.EqualTo(IPAddress.Loopback));
        }
        finally
        {
            await udp.StopAsync();
            udp.Dispose();
        }
    }

    /// <summary>A program listening where AgIO does (GPS_Out) receives PGN 100 (#337).</summary>
    [Test]
    public async Task SendToLoopback_reaches_a_listener_on_AgIOs_port()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { listener.Bind(new IPEndPoint(IPAddress.Any, 17777)); }
        catch (SocketException) { Assert.Ignore("port 17777 is held by another process on this machine"); }
        listener.ReceiveTimeout = 2000;

        var udp = new UdpCommunicationService(new Loopback());
        await udp.StartAsync();
        try
        {
            var pgn = PgnBuilder.BuildCorrectedPositionPgn(43.7128, -74.006, 90);
            udp.SendToLoopback(pgn);

            var buffer = new byte[64];
            int n = listener.Receive(buffer);
            Assert.That(buffer[..n], Is.EqualTo(pgn));
        }
        finally
        {
            await udp.StopAsync();
            udp.Dispose();
        }
    }

    /// <summary>The module's subnet comes from its IP; bytes 9–11 are where the scan came from (#334).</summary>
    [Test]
    public async Task ScanReply_ModuleSubnetFromIp_ScanSubnetFromBytes9To11()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Any, UdpCommunicationService.ModulePort));
        }
        catch (SocketException)
        {
            Assert.Ignore("port 9999 is held by another process on this machine");
        }

        var udp = new UdpCommunicationService(new Loopback());
        await udp.StartAsync();
        try
        {
            var reply = new byte[] { 0x80, 0x81, 126, 203, 7, 192, 168, 5, 126, 192, 168, 43, 0 };
            using var sender = new UdpClient();
            for (int attempt = 0; attempt < 20 && udp.GetScanReplySubnet() == null; attempt++)
            {
                sender.Send(reply, reply.Length, new IPEndPoint(IPAddress.Loopback, UdpCommunicationService.ModulePort));
                for (int wait = 0; wait < 20 && udp.GetScanReplySubnet() == null; wait++) await Task.Delay(25);
            }
            Assert.That(udp.GetModuleSubnet(), Is.EqualTo("192.168.5"));
            Assert.That(udp.GetScanReplySubnet(), Is.EqualTo("192.168.43"));
        }
        finally
        {
            await udp.StopAsync();
            udp.Dispose();
        }
    }

    [TestCase(UdpCommunicationService.Gps1Port, GpsSource.Gps1)]
    [TestCase(UdpCommunicationService.Gps2Port, GpsSource.Gps2)]
    [TestCase(UdpCommunicationService.ModulePort, GpsSource.ModulePort)]
    public async Task A_sentence_on_a_GPS_port_reaches_the_parser_with_its_source(int port, GpsSource expected)
    {
        // A running AgOpenWeb on this machine holds the port too (ReuseAddress lets both
        // bind, but the loopback datagram lands in one of them): skip rather than guess.
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch (SocketException)
        {
            Assert.Ignore($"port {port} is held by another process on this machine");
        }

        var udp = new UdpCommunicationService(new Loopback());
        var gps = Substitute.For<IGpsService>();
        var steer = new AutoSteerService(Substitute.For<ITrackGuidanceService>(), udp, gps, new ConfigurationStore());
        udp.SetAutoSteerService(steer);
        steer.Start();
        await udp.StartAsync();
        try
        {
            using var sender = new UdpClient();
            var bytes = Encoding.ASCII.GetBytes(Panda());
            bool seen = false;
            for (int attempt = 0; attempt < 20 && !seen; attempt++)
            {
                sender.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, port));
                for (int wait = 0; wait < 20 && !seen; wait++)
                {
                    await Task.Delay(25);
                    seen = gps.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGpsService.MarkRealGpsParsed));
                }
            }
            Assert.That(seen, Is.True, $"no fix parsed from port {port}");
            Assert.That(steer.LastGpsSource, Is.EqualTo(expected));
            Assert.That(udp.GetGpsSourceAddress(), Is.EqualTo(IPAddress.Loopback), "where the corrections go back to");
        }
        finally
        {
            steer.Stop();
            await udp.StopAsync();
            udp.Dispose();
        }
    }
}
