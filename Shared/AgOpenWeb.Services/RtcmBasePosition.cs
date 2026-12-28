// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Services;

/// <summary>Where the corrections' reference station stands, as its RTCM 1005 or 1006 message says.</summary>
/// <param name="StationId">The station's number in its messages (0 to 4095).</param>
/// <param name="Latitude">Degrees, WGS 84.</param>
/// <param name="Longitude">Degrees, WGS 84.</param>
/// <param name="IsVirtual">No real station: the network worked one out near the receiver (a VRS), so the distance to
/// it says little about the corrections.</param>
public readonly record struct RtcmBasePosition(int StationId, double Latitude, double Longitude, bool IsVirtual)
{
    // DF002 message number, DF003 station, DF021 ITRF year, DF022 to DF024 the systems, DF141 the virtual station's flag,
    // then the three coordinates from the Earth's centre (DF025 to DF027, 0.1 mm), a flag or two before each of the last two.
    private const int StationIdBit = 12, VirtualBit = 33, XBit = 34, YBit = 74, ZBit = 114, CoordinateBits = 38;
    private const int PayloadBytes = 19;                 // 1005; 1006 adds the antenna's height after it
    private const double CoordinateMetres = 0.0001;

    /// <summary>Reads a whole message, header and checksum included, as <see cref="RtcmFramer"/> hands it over. False for
    /// any other message, one cut short, or a base that does not know where it is (coordinates not on the Earth).</summary>
    public static bool TryRead(int messageType, ReadOnlySpan<byte> message, out RtcmBasePosition position)
    {
        position = default;
        if (messageType is not (1005 or 1006) || message.Length < PayloadBytes + RtcmFramer.Overhead) return false;

        ReadOnlySpan<byte> payload = message[3..^3];
        double x = Signed(payload, XBit) * CoordinateMetres;
        double y = Signed(payload, YBit) * CoordinateMetres;
        double z = Signed(payload, ZBit) * CoordinateMetres;
        double fromCentre = Math.Sqrt(x * x + y * y + z * z);
        if (fromCentre is < 6_330_000 or > 6_400_000) return false;

        var (latitude, longitude) = ToLatLon(x, y, z);
        position = new RtcmBasePosition((int)Unsigned(payload, StationIdBit, 12), latitude, longitude,
            Unsigned(payload, VirtualBit, 1) != 0);
        return true;
    }

    private static ulong Unsigned(ReadOnlySpan<byte> data, int bit, int count)
    {
        ulong value = 0;
        for (int i = bit; i < bit + count; i++)
            value = (value << 1) | (uint)((data[i >> 3] >> (7 - (i & 7))) & 1);
        return value;
    }

    private static long Signed(ReadOnlySpan<byte> data, int bit) =>
        (long)(Unsigned(data, bit, CoordinateBits) << (64 - CoordinateBits)) >> (64 - CoordinateBits);

    // Bowring's formula: exact to well under a millimetre near the ground.
    private static (double Latitude, double Longitude) ToLatLon(double x, double y, double z)
    {
        const double a = 6378137.0, f = 1 / 298.257223563, b = a * (1 - f);
        const double e2 = f * (2 - f), ep2 = e2 / (1 - e2);
        double p = Math.Sqrt(x * x + y * y);
        var (sin, cos) = Math.SinCos(Math.Atan2(z * a, p * b));
        double latitude = Math.Atan2(z + ep2 * b * sin * sin * sin, p - e2 * a * cos * cos * cos);
        return (latitude * 180 / Math.PI, Math.Atan2(y, x) * 180 / Math.PI);
    }
}
