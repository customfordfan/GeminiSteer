// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The base's position out of its RTCM 1005 / 1006 message (fork only; Derek, an installer, 22 Dec 2026: "how far from
/// your connected rtk base station you are"). The message below is the RTCM standard's own example of a 1005.
/// </summary>
[TestFixture]
public class RtcmBasePositionTests
{
    // Station 2003; X 1114104.5999, Y -4850729.7108, Z 3975521.4643 m from the Earth's centre.
    private static readonly byte[] Example = Convert.FromHexString("D300133ED7D30202980EDEEF34B4BD62AC0941986F33360B98");

    private static byte[] Changed(Action<byte[]> change, int payloadLength = 19)
    {
        var message = new byte[payloadLength + RtcmFramer.Overhead];
        Example.AsSpan(0, 3 + 19).CopyTo(message);
        message[2] = (byte)payloadLength;
        change(message);
        uint crc = RtcmFramer.Crc24Q(message.AsSpan(0, message.Length - 3));
        (message[^3], message[^2], message[^1]) = ((byte)(crc >> 16), (byte)(crc >> 8), (byte)crc);
        return message;
    }

    [Test]
    public void TheStandardsExample_IsReadWhereItStands()
    {
        Assert.That(RtcmBasePosition.TryRead(1005, Example, out var at), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(at.StationId, Is.EqualTo(2003));
            Assert.That(at.IsVirtual, Is.False);
            // back to metres from the Earth's centre, at the height the message gives
            var (x, y, z) = FromCentre(at.Latitude, at.Longitude, HeightOf(1114104.5999, -4850729.7108, 3975521.4643, at.Latitude));
            Assert.That(x, Is.EqualTo(1114104.5999).Within(0.001));
            Assert.That(y, Is.EqualTo(-4850729.7108).Within(0.001));
            Assert.That(z, Is.EqualTo(3975521.4643).Within(0.001));
        });
    }

    [Test]
    public void AMessageWithTheAntennasHeight_AndAVirtualStation_AreReadToo()
    {
        byte[] with = Changed(m =>
        {
            m[4] = (byte)((m[4] & 0x0F) | 0xE0);         // 1005 (0x3ED) to 1006 (0x3EE)
            m[3 + 4] |= 0x40;                            // the 34th bit: a virtual station
        }, payloadLength: 21);

        Assert.That(RtcmBasePosition.TryRead(1006, with, out var at), Is.True);
        Assert.That(at.IsVirtual, Is.True);
        RtcmBasePosition.TryRead(1005, Example, out var plain);
        Assert.That(at with { IsVirtual = false }, Is.EqualTo(plain));
    }

    [Test]
    public void AnotherMessage_OneCutShort_AndABaseThatDoesNotKnowWhereItIs_AreNotRead()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RtcmBasePosition.TryRead(1077, RtcmFramerTests.Message(1077, 40), out _), Is.False);
            Assert.That(RtcmBasePosition.TryRead(1005, RtcmFramerTests.Message(1005, 12), out _), Is.False);
            Assert.That(RtcmBasePosition.TryRead(1005, Changed(m => Array.Clear(m, 3 + 4, 15)), out _), Is.False, "all zero");
        });
    }

    [Test]
    public void TheStream_KeepsTheNewestPosition_AndForgetsItWithTheSession()
    {
        var stats = new RtcmStreamStats(new TestClock());
        stats.Reset();
        stats.Feed(RtcmFramerTests.Message(1077, 60));
        Assert.That(stats.Snapshot().Base, Is.Null, "no position message yet");
        stats.Feed(Example);
        stats.Feed(RtcmFramerTests.Message(1077, 60));
        Assert.That(stats.Snapshot().Base?.StationId, Is.EqualTo(2003));
        stats.Feed(Changed(m => Array.Clear(m, 3 + 4, 15)));
        Assert.That(stats.Snapshot().Base?.StationId, Is.EqualTo(2003), "an empty one does not take it away");
        stats.Reset();
        Assert.That(stats.Snapshot().Base, Is.Null, "another service: another base");
    }

    private const double A = 6378137.0, F = 1 / 298.257223563, E2 = F * (2 - F);

    private static double HeightOf(double x, double y, double z, double latitude)
    {
        double sin = Math.Sin(latitude * Math.PI / 180);
        return Math.Sqrt(x * x + y * y) / Math.Cos(latitude * Math.PI / 180) - A / Math.Sqrt(1 - E2 * sin * sin);
    }

    private static (double X, double Y, double Z) FromCentre(double latitude, double longitude, double height)
    {
        double lat = latitude * Math.PI / 180, lon = longitude * Math.PI / 180, n = A / Math.Sqrt(1 - E2 * Math.Sin(lat) * Math.Sin(lat));
        return ((n + height) * Math.Cos(lat) * Math.Cos(lon), (n + height) * Math.Cos(lat) * Math.Sin(lon),
            (n * (1 - E2) + height) * Math.Sin(lat));
    }
}
