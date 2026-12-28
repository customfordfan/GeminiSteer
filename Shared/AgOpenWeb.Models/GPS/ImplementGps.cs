// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Buffers.Text;

namespace AgOpenWeb.Models.GPS;

// A GPS on a trailed implement (fork only): a second AiO board on the implement, set to its "Implement" role, sends its
// positions to UDP 9990 and nothing to the program's 9999 (renatorgr/Boards, Firmware/v4.5_AiO_WEB README "Implement
// mode"). The app draws where the implement really is beside the model it steers by, and writes both to a file, so the
// model can be checked against the ground. It steers nothing.

/// <summary>The implement board's WORK input (AmpSeal pin 9), sent with each sentence by a board whose firmware knows it
/// (also with no position in the sentence): a sensor on the implement closes it to ground, for example with a drill's
/// wheels lifted off the ground, in work.</summary>
public enum ImplementWorkInput : byte
{
    /// <summary>Not sent (a firmware from before the field, or nothing heard).</summary>
    Unknown = 0,
    /// <summary>"W0": the input open.</summary>
    Open = 1,
    /// <summary>"W1": the input closed to ground (the board's WORK LED on).</summary>
    Closed = 2,
}

/// <summary>One position from the implement's GPS: a <c>$PANDA</c> (an F9P / X20P, the IMU's heading and roll in
/// tenths of a degree) or a <c>$PAOGI</c> (a UM982 or a dual F9P: the antennas' heading and the roll in degrees).</summary>
/// <param name="TimeCentiseconds">The receiver's time of day (UTC), in hundredths of a second; -1 none.</param>
/// <param name="Heading">Degrees; NaN with none (an empty field, a $PANDA with no IMU).</param>
/// <param name="HasDualHeading">The heading is the antennas' ($PAOGI), not an IMU's.</param>
/// <param name="Roll">Degrees, as the module sends it (no calibration); NaN with none.</param>
/// <param name="WorkInput">The board's WORK input, one more field after the yaw rate ("W1" / "W0").</param>
public readonly record struct ImplementGpsFix(
    int TimeCentiseconds,
    double Latitude,
    double Longitude,
    int FixQuality,
    int Satellites,
    double Hdop,
    double Altitude,
    double Age,
    double SpeedKnots,
    double Heading,
    bool HasDualHeading,
    double Roll,
    bool IsPaogi,
    ImplementWorkInput WorkInput = ImplementWorkInput.Unknown);

/// <summary>Reads the implement's sentences. Only <c>$PANDA</c> and <c>$PAOGI</c>, with a right checksum.</summary>
public static class ImplementGpsSentence
{
    private const int MaxFields = 20;

    /// <summary>One sentence (a datagram may end in CR LF). False for anything else.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out ImplementGpsFix fix) => TryParse(data, out fix, out _);

    /// <summary>Whether the line is a sentence that came whole: <c>$</c>, its body and the checksum of it.</summary>
    public static bool HasRightChecksum(ReadOnlySpan<byte> data) => TryBody(data, out _);

    // what stands between the $ and the *, of a sentence whose checksum is right (it may end in CR LF)
    private static bool TryBody(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> body)
    {
        body = default;
        int end = data.Length;
        while (end > 0 && (data[end - 1] == '\r' || data[end - 1] == '\n' || data[end - 1] == ' ' || data[end - 1] == 0)) end--;
        data = data[..end];
        if (data.Length < 12 || data[0] != '$') return false;
        int star = data.LastIndexOf((byte)'*');
        if (star < 0 || star + 3 != data.Length) return false;
        byte sum = 0;
        for (int i = 1; i < star; i++) sum ^= data[i];
        if (!Utf8Parser.TryParse(data.Slice(star + 1, 2), out byte given, out int used, 'X') || used != 2 || given != sum)
            return false;
        body = data.Slice(1, star - 1);
        return true;
    }

    /// <summary>One sentence (a datagram may end in CR LF). False for anything else, and
    /// <paramref name="workWithNoPosition"/> says when what was refused is the board's own sentence with no position
    /// in it: a right checksum, <c>$PANDA</c> / <c>$PAOGI</c>, its fields there, the latitude and the longitude both
    /// empty (the receiver has no antenna, or no sky yet; the board sends its sentences all the same). The board is there
    /// and so is its WORK input: the one that sentence ends with (Unknown from a firmware that does not send it);
    /// null for a sentence with a position and for anything that is not the board's.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out ImplementGpsFix fix, out ImplementWorkInput? workWithNoPosition)
        => TryParse(data, out fix, out workWithNoPosition, out _);

    /// <summary>As above, with <paramref name="timeCentiseconds"/>: the receiver's time of day on the board's sentence,
    /// with a position or without one (hundredths of a second; -1 none, or not the board's sentence). The receiver
    /// reads it to know a copy that came late from the sentence after it.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out ImplementGpsFix fix, out ImplementWorkInput? workWithNoPosition,
        out int timeCentiseconds)
    {
        fix = default;
        workWithNoPosition = null;
        timeCentiseconds = -1;
        if (!TryBody(data, out var body)) return false;
        Span<int> starts = stackalloc int[MaxFields];
        Span<int> ends = stackalloc int[MaxFields];
        int n = 0, from = 0;
        for (int i = 0; i <= body.Length && n < MaxFields; i++)
        {
            if (i == body.Length || body[i] == ',')
            {
                starts[n] = from; ends[n] = i; n++;
                from = i + 1;
            }
        }
        if (n < 14) return false;
        ReadOnlySpan<byte> F(int k, ReadOnlySpan<byte> b, Span<int> s, Span<int> e) => b[s[k]..e[k]];

        var type = F(0, body, starts, ends);
        bool paogi = type.SequenceEqual("PAOGI"u8);
        if (!paogi && !type.SequenceEqual("PANDA"u8)) return false;

        int time = ParseTime(F(1, body, starts, ends));
        var latField = F(2, body, starts, ends);
        var lonField = F(4, body, starts, ends);
        if (latField.Length == 0 && lonField.Length == 0)
        {
            workWithNoPosition = WorkField(body, starts, ends, n);
            timeCentiseconds = time;
            return false;
        }
        // a position that does not read, or half of one (a receiver with no sky leaves both empty), is not the board's
        // sentence with no position: nothing is taken from it, its WORK input neither (a right checksum on a field that
        // is not a number, or on one coordinate with no other, is a fault, not a receiver with no sky)
        double lat = ParseLatLon(latField);
        double lon = ParseLatLon(lonField);
        if (double.IsNaN(lat) || double.IsNaN(lon)) return false;
        timeCentiseconds = time;
        var ns = F(3, body, starts, ends);
        var ew = F(5, body, starts, ends);
        if (ns.Length > 0 && ns[0] == 'S') lat = -lat;
        if (ew.Length > 0 && ew[0] == 'W') lon = -lon;
        int fixQ = Int(F(6, body, starts, ends), 0);
        int sats = Int(F(7, body, starts, ends), 0);
        double hdop = Num(F(8, body, starts, ends));
        double alt = Num(F(9, body, starts, ends));
        double age = Num(F(10, body, starts, ends));
        double knots = Num(F(11, body, starts, ends));

        double heading = double.NaN, roll = double.NaN;
        var hf = F(12, body, starts, ends);
        var rf = F(13, body, starts, ends);
        if (paogi)
        {
            heading = Num(hf);
            roll = Num(rf);
        }
        else
        {
            // $PANDA: the IMU's heading and roll as whole tenths of a degree, 65535 = no IMU
            int h = Int(hf, 65535);
            if (h != 65535)
            {
                heading = h * 0.1;
                if (rf.Length > 0 && Utf8Parser.TryParse(rf, out int r, out int ru) && ru == rf.Length) roll = r * 0.1;
            }
        }
        fix = new ImplementGpsFix(time, lat, lon, fixQ, sats, hdop, alt, age, knots, heading,
            paogi && !double.IsNaN(heading), roll, paogi, WorkField(body, starts, ends, n));
        return true;
    }

    // after the pitch and the yaw rate, on a firmware that sends it: the board's WORK input, "W1" closed to ground,
    // "W0" open. Named by its letter, so another field added before it one day does not move it.
    private static ImplementWorkInput WorkField(ReadOnlySpan<byte> body, ReadOnlySpan<int> starts, ReadOnlySpan<int> ends, int n)
    {
        var work = ImplementWorkInput.Unknown;
        for (int k = 14; k < n; k++)
        {
            var wf = body[starts[k]..ends[k]];
            if (wf.Length != 2 || wf[0] != 'W') continue;
            if (wf[1] == '1') work = ImplementWorkInput.Closed;
            else if (wf[1] == '0') work = ImplementWorkInput.Open;
        }
        return work;
    }

    // hhmmss.ss -> hundredths of a second of the day; -1 when it does not read
    private static int ParseTime(ReadOnlySpan<byte> f)
    {
        if (f.Length < 6 || !Utf8Parser.TryParse(f, out double v, out int used) || used != f.Length) return -1;
        int hh = (int)(v / 10000), mm = (int)(v / 100) % 100;
        double ss = v - hh * 10000 - mm * 100;
        if (hh > 23 || mm > 59 || ss < 0 || ss >= 61) return -1;
        return hh * 360000 + mm * 6000 + (int)Math.Round(ss * 100);
    }

    // ddmm.mmmm (lat) or dddmm.mmmm (lon) -> degrees; NaN when empty or not a number
    private static double ParseLatLon(ReadOnlySpan<byte> f)
    {
        if (f.Length == 0 || !Utf8Parser.TryParse(f, out double v, out int used) || used != f.Length) return double.NaN;
        double deg = Math.Floor(v / 100);
        return deg + (v - deg * 100) / 60.0;
    }

    private static double Num(ReadOnlySpan<byte> f) =>
        f.Length > 0 && Utf8Parser.TryParse(f, out double v, out int used) && used == f.Length ? v : double.NaN;

    private static int Int(ReadOnlySpan<byte> f, int none)
    {
        if (f.Length == 0) return none;
        if (Utf8Parser.TryParse(f, out int v, out int used) && used == f.Length) return v;
        // a receiver may write the fix or the satellites as "4.0"
        return Utf8Parser.TryParse(f, out double d, out used) && used == f.Length ? (int)d : none;
    }
}

/// <summary>Where the implement is, from its GPS and the tractor's pin.</summary>
/// <param name="AntennaE">The position antenna on the field's plane.</param>
/// <param name="CentreE">The point of the implement's centre line under the antennas: the antenna's height through the
/// roll and its side offset taken out.</param>
/// <param name="HeadingRad">The implement's heading: from that point to the pin (a trailed implement's centre line runs
/// through its pin), radians, 0 north, clockwise.</param>
/// <param name="WorkE">Its working centre: the model's distance behind the pin along that heading.</param>
/// <param name="AcrossM">The working centre against the model's: + right of the model's heading, metres.</param>
/// <param name="AlongM">... + ahead of it.</param>
/// <param name="HeadingDiffDeg">Its heading less the model's, degrees.</param>
/// <param name="ReceiverHeadingDiffDeg">The receiver's own heading (a dual's, or an IMU's) less <paramref name="HeadingRad"/>,
/// degrees; NaN with none.</param>
public readonly record struct ImplementGpsPose(
    double AntennaE, double AntennaN,
    double CentreE, double CentreN,
    double HeadingRad,
    double WorkE, double WorkN,
    double AcrossM, double AlongM,
    double HeadingDiffDeg,
    double ReceiverHeadingDiffDeg)
{
    /// <summary>A tow-between tool only: where its hitch on the cart is (NaN for a single trailing tool).</summary>
    public double HitchE { get; init; } = double.NaN;
    public double HitchN { get; init; } = double.NaN;
    /// <summary>A tow-between tool only: the cart's heading, its hitch to the tractor's pin (NaN otherwise).</summary>
    public double TankHeadingRad { get; init; } = double.NaN;
    /// <summary>A tow-between tool only: the cart's hitch against the model's working centre, across (+ right) and
    /// along (+ ahead) the model's tool heading, as <see cref="AcrossM"/> (NaN otherwise): where the map draws it.</summary>
    public double HitchAcrossM { get; init; } = double.NaN;
    public double HitchAlongM { get; init; } = double.NaN;
}

/// <summary>The implement's pose from its antenna and the tractor's pin (the model's: the tractor's GPS places it to a
/// centimetre). Pure, for tests.</summary>
public static class ImplementGpsGeometry
{
    /// <summary>An antenna nearer the pin than this gives no heading.</summary>
    public const double MinPinDistance = 0.8;

    /// <param name="rollDeg">The implement's roll, calibrated (+ = tilted right, the tractor's convention); NaN = none.</param>
    /// <param name="receiverHeadingDeg">The receiver's own heading; NaN = none.</param>
    /// <param name="behindPin">The pin to the working centre (<c>RigGeometry.ToolBehindPivot</c>).</param>
    /// <param name="antennaHeight">The antenna's height over the ground (m).</param>
    /// <param name="antennaRight">How far right of the implement's centre line the position antenna is (m, - = left).</param>
    public static ImplementGpsPose? Solve(
        double antennaE, double antennaN, double rollDeg, double receiverHeadingDeg,
        double pinE, double pinN, double behindPin, double antennaHeight, double antennaRight,
        double modelWorkE, double modelWorkN, double modelHeadingRad)
    {
        double dx0 = pinE - antennaE, dy0 = pinN - antennaN;
        if (dx0 * dx0 + dy0 * dy0 < MinPinDistance * MinPinDistance) return null;

        // The heading sets which way "right" is for the roll and the side offset, and those move the point the heading
        // is taken from: three rounds settle it to well under a millimetre.
        double heading = Math.Atan2(dx0, dy0);
        double cE = antennaE, cN = antennaN;
        double roll = double.IsNaN(rollDeg) ? 0 : rollDeg * Math.PI / 180.0;
        for (int round = 0; round < 3; round++)
        {
            double rE = Math.Cos(heading), rN = -Math.Sin(heading);    // right of the heading
            // a tilt to the right carries a high antenna right of the ground under it (AntennaToPivotTransform)
            double side = -Math.Sin(roll) * antennaHeight - antennaRight;
            cE = antennaE + rE * side;
            cN = antennaN + rN * side;
            double dx = pinE - cE, dy = pinN - cN;
            if (dx * dx + dy * dy < MinPinDistance * MinPinDistance) return null;
            heading = Math.Atan2(dx, dy);
        }
        if (heading < 0) heading += 2 * Math.PI;

        double workE = pinE - Math.Sin(heading) * behindPin;
        double workN = pinN - Math.Cos(heading) * behindPin;
        double dE = workE - modelWorkE, dN = workN - modelWorkN;
        double across = dE * Math.Cos(modelHeadingRad) - dN * Math.Sin(modelHeadingRad);
        double along = dE * Math.Sin(modelHeadingRad) + dN * Math.Cos(modelHeadingRad);
        double headingDiff = Wrap180((heading - modelHeadingRad) * 180.0 / Math.PI);
        double receiverDiff = double.IsNaN(receiverHeadingDeg) ? double.NaN
            : Wrap180(receiverHeadingDeg - heading * 180.0 / Math.PI);
        return new ImplementGpsPose(antennaE, antennaN, cE, cN, heading, workE, workN, across, along, headingDiff, receiverDiff);
    }

    /// <summary>How far the two lengths of a tow-between chain may miss each other and still be read as touching: the
    /// receiver's noise and the measures taken with a tape.</summary>
    public const double ChainSlack = 0.5;

    /// <summary>
    /// A tow-between tool (the cart on the tractor's pin, the tool on the cart's rear hitch) from the tool's antenna:
    /// two lengths are known, the pin to the cart's rear hitch (<paramref name="tankToHitch"/>) and the cart's rear hitch
    /// to the antenna along the tool's centre line (<paramref name="antennaBehindHitch"/>), so the hitch is where the two
    /// circles meet, the one of the two nearer the model's. Null when the antenna is not placed (under
    /// <see cref="MinPinDistance"/> behind the hitch) or the chain does not reach (<see cref="ChainSlack"/>).
    /// </summary>
    /// <param name="behindHitch">The cart's rear hitch to the working centre (<c>RigGeometry.ToolBehindPivot</c>).</param>
    /// <param name="modelHeadingRad">The model's tool heading.</param>
    public static ImplementGpsPose? SolveTowBetween(
        double antennaE, double antennaN, double rollDeg, double receiverHeadingDeg,
        double pinE, double pinN, double tankToHitch, double antennaBehindHitch, double behindHitch,
        double antennaHeight, double antennaRight,
        double modelWorkE, double modelWorkN, double modelHeadingRad)
    {
        if (!(antennaBehindHitch >= MinPinDistance) || !(tankToHitch >= 0)) return null;
        double a = tankToHitch, b = antennaBehindHitch;
        double modelHitchE = modelWorkE + Math.Sin(modelHeadingRad) * behindHitch;
        double modelHitchN = modelWorkN + Math.Cos(modelHeadingRad) * behindHitch;

        // The tool's heading is the one unknown: it places the centre line's point under the antenna (the roll and the
        // side offset taken out across it) and the hitch b ahead of that point, and the hitch must be a from the pin.
        // Solved round the whole circle (a fixed-point loop swings between the two answers when the chain is near
        // straight): every heading where that distance crosses a, the one whose hitch is nearest the model's taken.
        double side = -Math.Sin(double.IsNaN(rollDeg) ? 0 : rollDeg * Math.PI / 180.0) * antennaHeight - antennaRight;
        double Miss(double th)
        {
            double s = Math.Sin(th), c = Math.Cos(th);
            double x = antennaE + c * side + s * b - pinE, y = antennaN - s * side + c * b - pinN;
            return Math.Sqrt(x * x + y * y) - a;
        }
        double HitchGap(double th)
        {
            double s = Math.Sin(th), c = Math.Cos(th);
            double x = antennaE + c * side + s * b - modelHitchE, y = antennaN - s * side + c * b - modelHitchN;
            return x * x + y * y;
        }
        const int Steps = 360;
        double best = double.NaN, bestGap = double.MaxValue;
        double closest = double.NaN, closestMiss = double.MaxValue;
        double th0 = 0, f0 = Miss(0);
        for (int i = 1; i <= Steps; i++)
        {
            double th1 = 2 * Math.PI * i / Steps, f1 = Miss(th1);
            if (Math.Abs(f1) < closestMiss) { closestMiss = Math.Abs(f1); closest = th1; }
            if ((f0 <= 0) != (f1 <= 0))
            {
                double lo = th0, hi = th1, flo = f0;
                for (int k = 0; k < 50; k++)
                {
                    double mid = 0.5 * (lo + hi), fm = Miss(mid);
                    if ((fm <= 0) == (flo <= 0)) { lo = mid; flo = fm; } else hi = mid;
                }
                double root = 0.5 * (lo + hi), gap = HitchGap(root);
                if (gap < bestGap) { bestGap = gap; best = root; }
            }
            th0 = th1; f0 = f1;
        }
        if (double.IsNaN(best))
        {
            // no crossing: the chain falls short or reaches past by a little (a tape's measure); the nearest it comes,
            // refined, if within the slack
            if (double.IsNaN(closest)) return null;
            double lo = closest - 2 * Math.PI / Steps, hi = closest + 2 * Math.PI / Steps;
            for (int k = 0; k < 60; k++)
            {
                double m1 = lo + (hi - lo) / 3, m2 = hi - (hi - lo) / 3;
                if (Math.Abs(Miss(m1)) < Math.Abs(Miss(m2))) hi = m2; else lo = m1;
            }
            best = 0.5 * (lo + hi);
            if (Math.Abs(Miss(best)) > ChainSlack) return null;
        }
        double heading = best;
        double rE = Math.Cos(heading), rN = -Math.Sin(heading);
        double cE = antennaE + rE * side, cN = antennaN + rN * side;
        double hE = cE + Math.Sin(heading) * b, hN = cN + Math.Cos(heading) * b;
        heading = (heading % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
        double tank = Math.Atan2(pinE - hE, pinN - hN);
        if (tank < 0) tank += 2 * Math.PI;

        double workE = hE - Math.Sin(heading) * behindHitch;
        double workN = hN - Math.Cos(heading) * behindHitch;
        double cosM = Math.Cos(modelHeadingRad), sinM = Math.Sin(modelHeadingRad);
        double dE = workE - modelWorkE, dN = workN - modelWorkN;
        double hdE = hE - modelWorkE, hdN = hN - modelWorkN;
        double receiverDiff = double.IsNaN(receiverHeadingDeg) ? double.NaN
            : Wrap180(receiverHeadingDeg - heading * 180.0 / Math.PI);
        return new ImplementGpsPose(antennaE, antennaN, cE, cN, heading, workE, workN,
            dE * cosM - dN * sinM, dE * sinM + dN * cosM,
            Wrap180((heading - modelHeadingRad) * 180.0 / Math.PI), receiverDiff)
        {
            HitchE = hE, HitchN = hN, TankHeadingRad = tank,
            HitchAcrossM = hdE * cosM - hdN * sinM, HitchAlongM = hdE * sinM + hdN * cosM,
        };
    }

    public static double Wrap180(double deg)
    {
        deg %= 360.0;
        if (deg > 180) deg -= 360;
        if (deg <= -180) deg += 360;
        return deg;
    }
}
