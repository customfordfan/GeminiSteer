// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.GPS;

/// <summary>Where a roll zero by turning round is (<see cref="RollTurnZero"/>).</summary>
public enum RollTurnStep : byte
{
    /// <summary>Nothing measured.</summary>
    Idle = 0,
    /// <summary>The roll of the first way being measured.</summary>
    FirstWay = 1,
    /// <summary>The first way measured: waiting for the implement or tractor turned round on the same spot.</summary>
    TurnRound = 2,
    /// <summary>The roll of the second way being measured.</summary>
    SecondWay = 3,
}

/// <summary>What a step of <see cref="RollTurnZero"/> came to.</summary>
public enum RollTurnEnd
{
    /// <summary>The first way measured: turn round and measure the second.</summary>
    FirstWayDone,
    /// <summary>Both ways measured: the zero is their mean.</summary>
    Kept,
    /// <summary>A measure that cannot be used (<see cref="RollTurnNews.Why"/>): the first way's is measured again from
    /// the start, the second way's from the turn round, the first way kept; but a zero over
    /// <see cref="RollTurnZero.MaxZeroDeg"/> (<see cref="RollTurnZero.ZeroTooBig"/>) ends the run, the
    /// first way dropped: it starts again from the first way (the board's mounting is checked first).</summary>
    Refused,
    /// <summary>The operator stopped it.</summary>
    Cancelled,
    /// <summary>The second way was not measured within <see cref="RollTurnZero.WaitMs"/>.</summary>
    Expired,
}

/// <summary>What the rule takes of one fix (<see cref="RollTurnZero"/>): the implement's GPS
/// (<see cref="ImplementGpsFix"/>, converted where it is passed) or the tractor's (<c>TractorRollTurnZeroService</c>).</summary>
/// <param name="Latitude">The antenna's place.</param>
/// <param name="FixQuality">The GGA quality: 4 RTK fixed.</param>
/// <param name="SpeedKmh">Speed over ground, km/h; NaN with none.</param>
/// <param name="Heading">The vehicle's heading, degrees: the antennas' with a dual receiver (an implement's board sends it so;
/// the tractor's is the receiver's with the dual heading offset added, as the heading fusion adds it), else an IMU's (a
/// <c>$PANDA</c>'s, the steer module's), whose north may be anywhere: with one antenna it only says the vehicle did not
/// turn; NaN with none.</param>
/// <param name="HasDualHeading">The heading is the antennas' (a dual receiver), not an IMU's or none.</param>
/// <param name="Roll">The roll as the board sends it (no invert, no zero), degrees; NaN when the fix carries none.</param>
public readonly record struct RollTurnFix(double Latitude, double Longitude, int FixQuality, double SpeedKmh,
    double Heading, bool HasDualHeading, double Roll)
{
    private const double KnotsToKmh = 1.852;

    /// <summary>The implement's fix: its speed is in knots. Implicit, so the implement's GPS passes its own fixes.</summary>
    public static implicit operator RollTurnFix(in ImplementGpsFix f) =>
        new(f.Latitude, f.Longitude, f.FixQuality, f.SpeedKnots * KnotsToKmh, f.Heading, f.HasDualHeading, f.Roll);
}

/// <summary>What one way measured: the roll as the board sends it (no invert, no zero), averaged.</summary>
/// <param name="RollDeg">The mean roll, degrees, as sent.</param>
/// <param name="SdDeg">Its standard deviation over the measure.</param>
/// <param name="Count">The fixes taken.</param>
/// <param name="HeadingDeg">The vehicle's heading: the antennas' (their circular mean) or, with one antenna, that of the
/// last metres driven onto the spot (<see cref="ApproachM"/>); NaN with none (a way by the drive not yet ended).</param>
/// <param name="Latitude">The antenna's mean place.</param>
public readonly record struct RollTurnWay(double RollDeg, double SdDeg, int Count, double HeadingDeg, double Latitude,
    double Longitude)
{
    /// <summary>With one antenna: the IMU's own heading over the way, its circular mean (its north is the IMU's, not the
    /// ground's); NaN with the antennas' heading.</summary>
    public double ImuHeadingDeg { get; init; } = double.NaN;
    /// <summary>With one antenna: how far back along the drive onto the spot its heading was taken from (metres, at least
    /// <see cref="RollTurnZero.ApproachM"/>); NaN with the antennas' heading.</summary>
    public double ApproachM { get; init; } = double.NaN;
    /// <summary>With one antenna: how far the IMU's heading strayed over those metres and from their end to the way's end
    /// (degrees, at most <see cref="RollTurnZero.MaxApproachTurnDeg"/>); NaN with the antennas' heading.</summary>
    public double ApproachTurnDeg { get; init; } = double.NaN;
    /// <summary>The way's heading was taken from the drive onto the spot (one antenna), not from the antennas.</summary>
    public bool ByDrive => double.IsFinite(ApproachM);
}

/// <summary>What happened, for the operator, the log and the calibration history.</summary>
/// <param name="Why">A refusal's short name (<see cref="RollTurnZero"/>'s constants); null otherwise.</param>
/// <param name="First">The first way, when it was measured.</param>
/// <param name="Second">The second way, when it was measured.</param>
/// <param name="Partial">What a refused or stopped measure had taken by then.</param>
/// <param name="ZeroDeg">The zero, in the units the setting keeps (after <i>Invert roll</i>); NaN until both ways.</param>
/// <param name="GroundDeg">The ground's roll on the spot, as the first way saw it (+ right side down); NaN until both.</param>
/// <param name="TurnDeg">How far the implement was turned between the two ways (0 to 180); NaN until both ways are in.</param>
/// <param name="ApartAcrossM">How far the point compared of the second way is from the first's, across the first way
/// (+ right): an implement's centre line, a tractor's rear axle; NaN until both ways are in.</param>
/// <param name="ApartAlongM">How far that point moved along the first way (+ ahead): on an implement the centre line's point at
/// the antenna, which moves twice the antenna's distance ahead of the wheels when they stand on the same spots; NaN until both
/// ways are in.</param>
public sealed record RollTurnNews(RollTurnEnd End, string? Why, RollTurnWay? First, RollTurnWay? Second,
    RollTurnWay? Partial, double ZeroDeg, double GroundDeg, double TurnDeg, double ApartAcrossM, double ApartAlongM);

/// <summary>What the card shows live of the last fix (<see cref="RollTurnZero.Checks"/>).</summary>
[Flags]
public enum RollTurnChecks : byte
{
    None = 0,
    /// <summary>A fix in the last 2 s.</summary>
    Heard = 1,
    /// <summary>RTK fixed.</summary>
    RtkFixed = 2,
    /// <summary>A heading the way can be measured by: the antennas' or, with one antenna (<see cref="ByDrive"/>), an IMU's
    /// with the last <see cref="RollTurnZero.ApproachM"/> driven straight onto the spot.</summary>
    Heading = 4,
    /// <summary>Standing still: under <see cref="RollTurnZero.MaxSpeedKmh"/> and, while a way is measured, within
    /// <see cref="RollTurnZero.MaxHeadingSpreadDeg"/> of its first fix's heading (both refuse it as
    /// <see cref="RollTurnZero.Moved"/>).</summary>
    Still = 8,
    /// <summary>Turned round from the first way within the tolerance.</summary>
    TurnedRound = 16,
    /// <summary>On the first way's spot.</summary>
    SameSpot = 32,
    /// <summary>Its roll read (a number in the sentence): a fix without it is refused as
    /// <see cref="RollTurnZero.NoRoll"/>, RTK fixed or not.</summary>
    RollRead = 64,
    /// <summary>No antennas' heading in the fix (one antenna): the way's heading is taken from the drive onto the spot, so
    /// <see cref="Heading"/> says that drive was seen (fork, 21 Dec 2026).</summary>
    ByDrive = 128,
}

/// <summary>Where the implement or tractor stands now against its first way, for the card while it is turned round
/// (<see cref="RollTurnZero.Live"/>): the same sums the end makes with the second way's means.</summary>
/// <param name="TurnDeg">How far it is turned from the first way's heading (0 to 180).</param>
/// <param name="OffRoundDeg">How far its heading is from the first way's turned round exactly (-180 to 180, + clockwise:
/// pointing right of it): what the card's bar shows.</param>
/// <param name="AcrossM">The point compared (an implement's centre line, a tractor's rear axle) from the first way's, across
/// the first way (+ right).</param>
/// <param name="AlongM">That point from the first way's, along it (+ ahead).</param>
public readonly record struct RollTurnLive(double TurnDeg, double OffRoundDeg, double AcrossM, double AlongM)
{
    /// <summary>How far along is still the same spot (<see cref="RollTurnZero.MaxAlongM"/>, the rule's own).</summary>
    public double MaxAlongM { get; init; } = RollTurnZero.MaxApartAlongM;
    /// <summary>Turned round within <see cref="RollTurnZero.TurnToleranceDeg"/>.</summary>
    public bool TurnedRound => Math.Abs(TurnDeg - 180) <= RollTurnZero.TurnToleranceDeg;
    /// <summary>On the first way's spot: within <see cref="RollTurnZero.MaxApartAcrossM"/> across and
    /// <see cref="MaxAlongM"/> along.</summary>
    public bool SameSpot => Math.Abs(AcrossM) <= RollTurnZero.MaxApartAcrossM && Math.Abs(AlongM) <= MaxAlongM;
}

/// <summary>
/// A roll zero with no level ground (fork only), for a trailed implement's GPS (<c>ImplementGpsService</c>) and for the
/// tractor's (<c>TractorRollTurnZeroService</c>, the steer wizard's Roll step). First a tester's seed drill, 8 Dec 2026: no
/// level place long enough for the tractor and the drill; then his tractor, whose yard looks level and is not. The drill rolls on its own (a horizontal pin at the tractor's arms), so only the
/// spots its own wheels stand on matter: its roll is measured standing still one way, then with the drill turned round
/// and its wheels on the same spots. The ground's roll is seen with one sign each way and the board's mounting error
/// with the same sign both ways, so the mean of the two readings is the mounting error (the zero) and half their
/// difference is the ground's roll. Each way is the mean of <see cref="MeasureMs"/> of fixes, all RTK fixed and
/// standing still (the drill's roll on a dual receiver reads 0 without RTK fixed, and wanders by a few hundredths of a
/// degree between fixes). A tractor's front axle swings on its pin, so on a tractor it is the rear wheels that stand on the
/// same spots, swapped: the point compared is the rear axle's middle, the antenna less its place ahead of the axle and right
/// of the centre (<c>antennaAheadM</c>, <c>antennaRightM</c>; an implement gives only the second), within
/// <see cref="TractorMaxApartAlongM"/> along. Pure: the service gives it every fix heard and looks at it on its timer.
/// <para><b>With one antenna and an IMU</b> (21 Dec 2026; the tester asked whether a single antenna could do it, and agreed
/// to this): standing, one antenna gives no heading, and an IMU's drifts and points to a north of its own, so neither can
/// check the turn round or put the antenna's place back to the rear axle. A way's heading is then that of the last
/// <see cref="ApproachM"/> or more driven onto the spot (<see cref="Track"/>: every fix heard, a point kept every
/// <see cref="TrailStepM"/>; RTK fixed, each with the IMU's heading), driven within <see cref="ApproachMaxAgeMs"/> of the
/// press, and the IMU only has to show the vehicle went straight over them and did not turn after: its heading within
/// <see cref="MaxApproachTurnDeg"/> of where the drive ended, over the drive and over the way (a gyro's drift over a few
/// minutes is a fraction of that). The rest is the antennas' rule: 180 ± 5°, the same spot, sd 0.3°. RTK fixed, the
/// position over 3 m gives the heading within a degree. Driven backwards onto the spot both ways, the turn reads the same
/// and the zero is right; one way backwards reads no turn, and the spot is then off by four times the antenna's place.</para>
/// </summary>
public sealed class RollTurnZero
{
    /// <summary>How long each way is measured (by the fixes' arrival).</summary>
    public const long MeasureMs = 10_000;
    /// <summary>Fewer fixes than this in a way (the board sending slowly) is no measure.</summary>
    public const int MinFixes = 50;
    /// <summary>Faster than this (km/h) at any fix, the implement is not standing still.</summary>
    public const double MaxSpeedKmh = 0.5;
    /// <summary>A heading further than this (degrees) from the way's first is the implement turning.</summary>
    public const double MaxHeadingSpreadDeg = 5.0;
    /// <summary>A roll wandering more than this (standard deviation, degrees) over a way is no measure.</summary>
    public const double MaxSdDeg = 0.3;
    /// <summary>The second way's heading must be within this of the first's turned round (degrees). Off round by an angle,
    /// the ground's slope along the way leaks into the zero by half its sine: at 5° a slope of 5° along it leaves 0.22°;
    /// at the 20° allowed first, 0.86° (Sourcery on fork #651). The wheels on their two marks, 2 m apart, give the turn
    /// within a few degrees.</summary>
    public const double TurnToleranceDeg = 5.0;
    /// <summary>The point compared of the second way (an implement's centre line, a tractor's rear axle) further across
    /// than this from the first's (metres) is not the same spot. The zero takes out the ground's roll only with the wheels
    /// back on the same ground, swapped: on a 1.81 m track 1 cm of height under one rear tyre is 0.32° of roll and 0.16° in
    /// the zero, 0.8 cm across on the ground with the antenna 2.8 m up. 0.5 m was allowed first, which on a rough field
    /// can put 1 to 3 cm of height under a tyre (Renato, 22 Dec 2026: "não é preciso o local onde as rodas param ser mais
    /// exacto?"). Not tighter: the point is worked out from the antenna's place, and an error in that place shows twice
    /// over when turned round, so 10 cm or less could refuse wheels standing on their marks.</summary>
    public const double MaxApartAcrossM = 0.15;
    /// <summary>On an implement, the antenna's spot further along than this (metres) is not the same spot: an antenna ahead
    /// of or behind the wheels moves twice that distance when the implement turns round about them.</summary>
    public const double MaxApartAlongM = 5.0;
    /// <summary>On a tractor, its rear axle's middle further along than this (metres) is not the same spot: the antenna's
    /// place ahead of the axle is taken out, so only how the wheels were put on their marks is left, and twice an error in
    /// that place (<i>Antenna pivot distance</i>). 1 m was allowed first (<see cref="MaxApartAcrossM"/>).</summary>
    public const double TractorMaxApartAlongM = 0.25;
    /// <summary>No fix for this long (ms) while measuring: the board is silent.</summary>
    public const long SilentMs = 2_000;
    /// <summary>The second way not measured this long (ms) after the first: started again.</summary>
    public const long WaitMs = 30 * 60_000;
    /// <summary>The setting's own limit (degrees, <c>ConnectionConfig.ImplementGpsRollZero</c>).</summary>
    public const double MaxZeroDeg = 20.0;
    /// <summary>With one antenna, a way's heading is that of at least this many metres driven onto the spot: RTK fixed
    /// (a centimetre or two), 3 m give it within a degree.</summary>
    public const double ApproachM = 3.0;
    /// <summary>With one antenna, the IMU's heading may stray this far (degrees) from where the drive onto the spot ended,
    /// over the drive and over the way: more, the drive was not straight (its heading is not the vehicle's) or the vehicle
    /// turned after it. Within 2° each way, the turn is told within 4°.</summary>
    public const double MaxApproachTurnDeg = 2.0;
    /// <summary>With one antenna, the drive onto the spot must have started at most this long (ms) before the way's press:
    /// the IMU's drift standing is a fraction of a degree in it.</summary>
    public const long ApproachMaxAgeMs = 120_000;
    /// <summary>A point of the drive is kept once this far (metres) from the last one kept: a standing vehicle's noise adds
    /// none.</summary>
    public const double TrailStepM = 0.1;
    /// <summary>The points of the drive kept: at least 6.4 m, over twice <see cref="ApproachM"/>.</summary>
    internal const int TrailPoints = 64;

    // a refusal's short name: the page and the log put it into words
    public const string NotRtk = "not_rtk";
    public const string NoRoll = "no_roll";
    public const string NoHeading = "no_heading";
    public const string Moved = "moved";
    public const string Silent = "silent";
    public const string TooFew = "too_few";
    public const string Unsteady = "unsteady";
    public const string NotTurned = "not_turned";
    public const string NotSamePlace = "not_same_place";
    public const string ZeroTooBig = "zero_too_big";
    /// <summary>One antenna: no <see cref="ApproachM"/> driven onto the spot, RTK fixed and with the IMU's heading, in the
    /// <see cref="ApproachMaxAgeMs"/> before the press.</summary>
    public const string NoApproach = "no_approach";
    /// <summary>One antenna: the IMU turned more than <see cref="MaxApproachTurnDeg"/> over the drive onto the spot or after
    /// it.</summary>
    public const string NotStraight = "not_straight";

    private const double EarthRadiusM = 6_371_000;

    // What every fix of a way must be, as the card shows it live before and while it measures (Add refuses a way on the
    // first fix that is not).
    /// <summary>RTK fixed: a dual receiver's roll reads 0 without it.</summary>
    public static bool IsRtkFixed(in RollTurnFix fix) => fix.FixQuality == 4;
    /// <summary>With the antennas' heading (a dual receiver's <c>$PAOGI</c>); without it, the way's heading is taken from
    /// the drive onto the spot and the fix's own (an IMU's) only says the vehicle did not turn.</summary>
    public static bool HasDualHeading(in RollTurnFix fix) => fix.HasDualHeading && double.IsFinite(fix.Heading);
    /// <summary>Standing still: under <see cref="MaxSpeedKmh"/>; a speed below 0, or no number, is not (Sourcery on
    /// fork #651).</summary>
    public static bool IsStill(in RollTurnFix fix) => fix.SpeedKmh >= 0 && fix.SpeedKmh < MaxSpeedKmh;

    /// <summary>A rule for an implement (<paramref name="maxAlongM"/> <see cref="MaxApartAlongM"/>) or a tractor
    /// (<see cref="TractorMaxApartAlongM"/>).</summary>
    public RollTurnZero(double maxAlongM = MaxApartAlongM) => MaxAlongM = maxAlongM;

    /// <summary>How far along the point compared may be from the first way's and still be the same spot (metres).</summary>
    public double MaxAlongM { get; }

    private long _fromMs, _firstAtMs = -1, _lastAtMs, _turnFromMs;
    private int _count;
    private double _mean, _m2;               // Welford's running mean and sum of squares
    private double _sinSum, _cosSum, _headingFirst = double.NaN;
    private int _headingCount;
    private double _latSum, _lonSum, _lon0;   // the longitudes from the way's first, across ±180
    private bool _wayByAntennas;              // the way's first fix had the antennas' heading; else one antenna

    // The drive onto the spot (one antenna, Track): a point kept every TrailStepM, the newest at _trailNext - 1.
    private readonly long[] _trailMs = new long[TrailPoints];
    private readonly double[] _trailLat = new double[TrailPoints], _trailLon = new double[TrailPoints],
        _trailYaw = new double[TrailPoints];
    private int _trailCount, _trailNext;
    private long _trailHeardMs = long.MinValue / 2;   // the last fix heard, kept or not

    /// <summary>Where it is.</summary>
    public RollTurnStep Step { get; private set; }

    /// <summary>The first way, once measured (kept while the second is measured again).</summary>
    public RollTurnWay? First { get; private set; }

    /// <summary>Starts the first way: the fixes arriving from <paramref name="nowMs"/> on are measured. Starts again
    /// from wherever it was.</summary>
    public void Begin(long nowMs)
    {
        First = null;
        StartWay(RollTurnStep.FirstWay, nowMs);
    }

    /// <summary>Starts the second way (the implement turned round on the same spot); false unless the first way is
    /// measured and nothing is being measured.</summary>
    public bool Second(long nowMs)
    {
        // not from a first way older than the wait, which the look has not ended yet (Sourcery on fork #651)
        if (Step != RollTurnStep.TurnRound || nowMs - _turnFromMs > WaitMs) return false;
        StartWay(RollTurnStep.SecondWay, nowMs);
        return true;
    }

    /// <summary>Stops it; null when nothing was started.</summary>
    public RollTurnNews? Cancel()
    {
        if (Step == RollTurnStep.Idle) return null;
        var news = News(RollTurnEnd.Cancelled, null, Measuring ? WaySoFar() : null);
        Step = RollTurnStep.Idle;
        First = null;
        return news;
    }

    /// <summary>The seconds of the measure still to go (0 when nothing is measured).</summary>
    public double SecondsLeft => !Measuring ? 0
        : _firstAtMs < 0 ? MeasureMs / 1000.0
        : Math.Max(0, MeasureMs - (_lastAtMs - _firstAtMs)) / 1000.0;

    private bool Measuring => Step is RollTurnStep.FirstWay or RollTurnStep.SecondWay;

    /// <summary>A fix heard at <paramref name="arrivedMs"/> is one the way being measured takes (or refuses), not one
    /// heard before its press: the service pins the board followed to the first way's first such fix.</summary>
    public bool Measures(long arrivedMs) => Measuring && arrivedMs >= _fromMs;

    private void StartWay(RollTurnStep step, long nowMs)
    {
        Step = step;
        _fromMs = nowMs;
        _firstAtMs = -1;
        _lastAtMs = nowMs;
        _count = 0;
        _mean = 0; _m2 = 0;
        _sinSum = 0; _cosSum = 0; _headingFirst = double.NaN; _headingCount = 0;
        _latSum = 0; _lonSum = 0;
    }

    /// <summary>A fix heard at <paramref name="arrivedMs"/>. While a way is measured it is taken, or the way refused;
    /// the way's last fix ends it. <paramref name="antennaRightM"/>, <paramref name="invert"/> and
    /// <paramref name="antennaAheadM"/> are the settings (<i>Antenna right of centre</i>, <i>Invert roll</i>; a tractor's
    /// antenna ahead of its rear axle) the run started with, put on both ways alike when both are
    /// in (the service stops the run when they change: Sourcery on fork #651): each way keeps the antenna's place and the
    /// roll as sent. Every fix must have a heading: the antennas' (a dual receiver's <c>$PAOGI</c>), or with one antenna an
    /// IMU's (a <c>$PANDA</c>'s, the steer module's), and then the way's heading is that of the drive onto the spot, which
    /// must be there at the way's first fix and at its end (<see cref="Track"/>, <see cref="NoApproach"/>,
    /// <see cref="NotStraight"/>); a way's fixes are all of one kind (a dual receiver losing its heading mid-way is refused
    /// as <see cref="NoHeading"/>). Without either the turn round and the spot can't be checked, and a
    /// zero would be kept unchecked. Fixes more than <see cref="SilentMs"/> apart refuse the way, as the look does when
    /// it comes in time: a host loop held up across the gap did not (Sourcery on fork #651); so does a first fix more
    /// than that after the press, as the look would have (the same rule, <c>Math.Max(_lastAtMs, _fromMs)</c>).</summary>
    /// <returns>What it came to, when it came to something; null while it goes on or with nothing being measured.</returns>
    public RollTurnNews? Add(in RollTurnFix fix, long arrivedMs, double antennaRightM, bool invert, double antennaAheadM = 0)
    {
        if (!Measuring || arrivedMs < _fromMs) return null;
        if (arrivedMs - Math.Max(_lastAtMs, _fromMs) > SilentMs) return Refuse(Silent);
        if (!IsRtkFixed(fix)) return Refuse(NotRtk);
        if (!double.IsFinite(fix.Roll)) return Refuse(NoRoll);
        bool byAntennas = HasDualHeading(fix);
        // neither the antennas' heading nor an IMU's; or not the kind the way started with
        if (!double.IsFinite(fix.Heading) || _count > 0 && byAntennas != _wayByAntennas) return Refuse(NoHeading);
        if (!IsStill(fix)) return Refuse(Moved);
        // one antenna: the way's heading is the drive's, so with none there is nothing to measure it by; told at its first
        // fix, not 10 s later
        if (_count == 0 && !byAntennas
            && Approach(fix.Latitude, fix.Longitude, fix.Heading, _fromMs, out _, out _, out _) is { } noDrive)
            return Refuse(noDrive);
        if (double.IsNaN(_headingFirst)) _headingFirst = fix.Heading;
        else if (Math.Abs(AngleDiff(fix.Heading, _headingFirst)) > MaxHeadingSpreadDeg) return Refuse(Moved);
        double h = fix.Heading * Math.PI / 180;
        _sinSum += Math.Sin(h); _cosSum += Math.Cos(h); _headingCount++;
        if (_firstAtMs < 0) _firstAtMs = arrivedMs;
        _lastAtMs = Math.Max(_lastAtMs, arrivedMs);
        if (_count == 0) { _lon0 = fix.Longitude; _wayByAntennas = byAntennas; }
        _count++;
        double d = fix.Roll - _mean;
        _mean += d / _count;
        _m2 += d * (fix.Roll - _mean);
        _latSum += fix.Latitude; _lonSum += WrapLongitude(fix.Longitude - _lon0);
        if (_lastAtMs - _firstAtMs < MeasureMs) return null;

        var way = WaySoFar();
        if (way.Count < MinFixes) return Refuse(TooFew);
        if (way.SdDeg > MaxSdDeg) return Refuse(Unsteady);
        if (!_wayByAntennas)
        {
            // one antenna: the heading of the drive onto the way's mean place, the IMU straight over it and over the way
            if (Approach(way.Latitude, way.Longitude, way.ImuHeadingDeg, _fromMs, out double drive, out double backM,
                    out double strayDeg) is { } why)
                return Refuse(why);
            way = way with { HeadingDeg = drive, ApproachM = backM, ApproachTurnDeg = strayDeg };
        }
        if (Step == RollTurnStep.FirstWay)
        {
            First = way;
            Step = RollTurnStep.TurnRound;
            _turnFromMs = arrivedMs;
            return News(RollTurnEnd.FirstWayDone, null, null);
        }
        return BothWays(First!.Value, way, antennaRightM, antennaAheadM, invert);
    }

    /// <summary>On a timer: a board gone silent while measuring, or a second way never measured.</summary>
    public RollTurnNews? Look(long nowMs)
    {
        if (Measuring && nowMs - Math.Max(_lastAtMs, _fromMs) > SilentMs) return Refuse(Silent);
        if (Step == RollTurnStep.TurnRound && nowMs - _turnFromMs > WaitMs)
        {
            var news = News(RollTurnEnd.Expired, null, null);
            Step = RollTurnStep.Idle;
            First = null;
            return news;
        }
        return null;
    }

    private RollTurnNews BothWays(RollTurnWay first, RollTurnWay second, double antennaRightM, double antennaAheadM, bool invert)
    {
        double sign = invert ? -1 : 1;
        double zero = sign * (first.RollDeg + second.RollDeg) / 2;
        double ground = sign * (first.RollDeg - second.RollDeg) / 2;
        // every fix had a heading (Add), so each way has one; a number that is none is refused, never kept unchecked
        var (turn, across, along) = Apart(first, second.Latitude, second.Longitude, second.HeadingDeg, antennaRightM, antennaAheadM);
        var where = new RollTurnLive(turn, AngleDiff(second.HeadingDeg, first.HeadingDeg + 180), across, along)
            { MaxAlongM = MaxAlongM };   // the card's rule too
        string? why = !where.TurnedRound ? NotTurned
            : !where.SameSpot ? NotSamePlace
            : !(Math.Abs(zero) <= MaxZeroDeg) ? ZeroTooBig
            : null;
        var news = new RollTurnNews(why == null ? RollTurnEnd.Kept : RollTurnEnd.Refused, why, first, second, null,
            zero, ground, turn, across, along);
        // kept, or a zero no setting can hold: done, the first way dropped (RollTurnEnd.Refused says so). Not turned round
        // or not the same spot: the first way is kept and the second is measured again once the implement is put right.
        Step = why is null or ZeroTooBig ? RollTurnStep.Idle : RollTurnStep.TurnRound;
        if (Step == RollTurnStep.Idle) First = null;
        return news;
    }

    /// <summary>Where the implement or tractor stands now against its first way, from <paramref name="fix"/>, for the card
    /// while it is turned round (the end's own sums, with this fix in place of the second way's means); null before the
    /// first way is measured, or with no place or no heading: the antennas', or with one antenna the drive onto where the
    /// fix stands (<see cref="Track"/>, by the last fix heard: the card follows it as the vehicle is driven onto the
    /// marks). <paramref name="antennaRightM"/> and <paramref name="antennaAheadM"/> as for <see cref="Add"/>.</summary>
    public RollTurnLive? Live(in RollTurnFix fix, double antennaRightM, double antennaAheadM = 0)
    {
        if (First is not { } first || !double.IsFinite(fix.Latitude) || !double.IsFinite(fix.Longitude)
            || HeadingNow(fix) is not { } heading)
            return null;
        var (turn, across, along) = Apart(first, fix.Latitude, fix.Longitude, heading, antennaRightM, antennaAheadM);
        return new RollTurnLive(turn, AngleDiff(heading, first.HeadingDeg + 180), across, along) { MaxAlongM = MaxAlongM };
    }

    // The heading a fix stands with: the antennas', or with one antenna the drive's onto where it stands (null with none).
    private double? HeadingNow(in RollTurnFix fix)
    {
        if (HasDualHeading(fix)) return fix.Heading;
        if (!double.IsFinite(fix.Heading)) return null;
        return Approach(fix.Latitude, fix.Longitude, fix.Heading, _trailHeardMs, out double drive, out _, out _) == null
            ? drive : null;
    }

    /// <summary>What the card shows live of <paramref name="fix"/>, the last heard (<paramref name="heard"/>: in the
    /// last 2 s): the checks every fix of a way must pass and, once the first way is measured, whether it is turned round
    /// on the same spot (<paramref name="live"/>, null before).</summary>
    public RollTurnChecks Checks(in RollTurnFix fix, bool heard, double antennaRightM, out RollTurnLive? live,
        double antennaAheadM = 0)
    {
        live = null;
        if (!heard) return RollTurnChecks.None;
        var c = RollTurnChecks.Heard;
        if (IsRtkFixed(fix)) c |= RollTurnChecks.RtkFixed;
        if (double.IsFinite(fix.Roll)) c |= RollTurnChecks.RollRead;
        if (!HasDualHeading(fix)) c |= RollTurnChecks.ByDrive;   // one antenna: Heading says the drive onto the spot was seen
        if (HeadingNow(fix) != null) c |= RollTurnChecks.Heading;
        if (IsStill(fix) && !TurnedSinceTheWaysFirstFix(fix)) c |= RollTurnChecks.Still;
        live = Live(fix, antennaRightM, antennaAheadM);
        if (live is { TurnedRound: true }) c |= RollTurnChecks.TurnedRound;
        if (live is { SameSpot: true }) c |= RollTurnChecks.SameSpot;
        return c;
    }

    // A way being measured refuses a fix more than MaxHeadingSpreadDeg from its first fix's heading as moved (Add): the
    // card's Still is red then too (Sourcery on fork #653).
    private bool TurnedSinceTheWaysFirstFix(in RollTurnFix fix) =>
        Measuring && !double.IsNaN(_headingFirst) && double.IsFinite(fix.Heading)
        && Math.Abs(AngleDiff(fix.Heading, _headingFirst)) > MaxHeadingSpreadDeg;

    /// <summary>Every fix heard at <paramref name="arrivedMs"/>, measured or not, in the order heard (the service gives it
    /// each before <see cref="Add"/>): the drive onto the spot a way with one antenna takes its heading from. A point is
    /// kept every <see cref="TrailStepM"/>, with the IMU's heading; a fix that can't be one (the antennas' heading, not
    /// RTK fixed, no IMU heading, no place) or a silence of <see cref="SilentMs"/> starts the drive again, so it is RTK
    /// fixed and with the IMU's heading all along.</summary>
    public void Track(in RollTurnFix fix, long arrivedMs)
    {
        if (arrivedMs - _trailHeardMs > SilentMs) _trailCount = 0;
        _trailHeardMs = arrivedMs;
        if (HasDualHeading(fix) || !IsRtkFixed(fix) || !double.IsFinite(fix.Heading)
            || !double.IsFinite(fix.Latitude) || !double.IsFinite(fix.Longitude))
        {
            _trailCount = 0;
            return;
        }
        if (_trailCount > 0)
        {
            int newest = (_trailNext + TrailPoints - 1) % TrailPoints;
            if (MetresApart(_trailLat[newest], _trailLon[newest], fix.Latitude, fix.Longitude) < TrailStepM) return;
        }
        _trailMs[_trailNext] = arrivedMs;
        _trailLat[_trailNext] = fix.Latitude;
        _trailLon[_trailNext] = fix.Longitude;
        _trailYaw[_trailNext] = fix.Heading;
        _trailNext = (_trailNext + 1) % TrailPoints;
        if (_trailCount < TrailPoints) _trailCount++;
    }

    // One antenna: the heading of the drive onto (lat, lon), from the newest point kept at least ApproachM from it, which
    // must have been driven at most ApproachMaxAgeMs before atMs; the IMU's heading over the drive and yawNow (the
    // vehicle's IMU heading there now) within MaxApproachTurnDeg of where the drive ended. Null when it holds; else why.
    private string? Approach(double lat, double lon, double yawNow, long atMs, out double headingDeg, out double backM,
        out double strayDeg)
    {
        headingDeg = double.NaN; backM = double.NaN; strayDeg = double.NaN;
        if (_trailCount == 0 || !double.IsFinite(yawNow)) return NoApproach;
        int newest = (_trailNext + TrailPoints - 1) % TrailPoints;
        double yawEnd = _trailYaw[newest];
        double stray = Math.Abs(AngleDiff(yawNow, yawEnd));
        for (int k = 0; k < _trailCount; k++)
        {
            int i = (newest - k + TrailPoints) % TrailPoints;
            if (atMs - _trailMs[i] > ApproachMaxAgeMs) return NoApproach;
            stray = Math.Max(stray, Math.Abs(AngleDiff(_trailYaw[i], yawEnd)));
            double d = MetresApart(_trailLat[i], _trailLon[i], lat, lon);
            if (d < ApproachM) continue;
            backM = d;
            strayDeg = stray;
            if (stray > MaxApproachTurnDeg) return NotStraight;
            double dn = (lat - _trailLat[i]) * Math.PI / 180 * EarthRadiusM;
            double de = WrapLongitude(lon - _trailLon[i]) * Math.PI / 180 * EarthRadiusM * Math.Cos(_trailLat[i] * Math.PI / 180);
            headingDeg = Normalize(Math.Atan2(de, dn) * 180 / Math.PI);
            return null;
        }
        return NoApproach;
    }

    private static double MetresApart(double lat1, double lon1, double lat2, double lon2)
    {
        double dn = (lat2 - lat1) * Math.PI / 180 * EarthRadiusM;
        double de = WrapLongitude(lon2 - lon1) * Math.PI / 180 * EarthRadiusM * Math.Cos(lat1 * Math.PI / 180);
        return Math.Sqrt(dn * dn + de * de);
    }

    // How far a place and heading are from the first way's: the turn (0 to 180) and the point compared (the antenna moved
    // left by its place right of the centre, along each way's right, and back by its place ahead, along each way's heading:
    // an implement's centre line, a tractor's rear axle) across and along the first way.
    private static (double Turn, double Across, double Along) Apart(RollTurnWay first, double lat, double lon,
        double headingDeg, double antennaRightM, double antennaAheadM)
    {
        double turn = Math.Abs(AngleDiff(headingDeg, first.HeadingDeg));
        double h1 = first.HeadingDeg * Math.PI / 180, h2 = headingDeg * Math.PI / 180;
        double latRad = first.Latitude * Math.PI / 180;
        double dn = (lat - first.Latitude) * Math.PI / 180 * EarthRadiusM;
        double de = WrapLongitude(lon - first.Longitude) * Math.PI / 180 * EarthRadiusM * Math.Cos(latRad);
        // the point = the antenna - right x (cos h, -sin h) - ahead x (sin h, cos h), east and north, each way's own h
        double ce = de - antennaRightM * Math.Cos(h2) + antennaRightM * Math.Cos(h1)
            - antennaAheadM * Math.Sin(h2) + antennaAheadM * Math.Sin(h1);
        double cn = dn + antennaRightM * Math.Sin(h2) - antennaRightM * Math.Sin(h1)
            - antennaAheadM * Math.Cos(h2) + antennaAheadM * Math.Cos(h1);
        return (turn, ce * Math.Cos(h1) - cn * Math.Sin(h1), ce * Math.Sin(h1) + cn * Math.Cos(h1));
    }

    private RollTurnNews Refuse(string why)
    {
        var news = News(RollTurnEnd.Refused, why, WaySoFar());
        // the first way from the start again; the second way from the turn round, the first way kept
        if (Step == RollTurnStep.FirstWay) { Step = RollTurnStep.Idle; First = null; }
        else Step = RollTurnStep.TurnRound;
        return news;
    }

    private RollTurnNews News(RollTurnEnd end, string? why, RollTurnWay? partial) =>
        new(end, why, First, null, partial, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);

    // The way so far: its headings' mean is the antennas' heading, or with one antenna the IMU's (the way's own heading is
    // then the drive's, set at its end).
    private RollTurnWay WaySoFar()
    {
        double headings = _headingCount > 0 ? Normalize(Math.Atan2(_sinSum, _cosSum) * 180 / Math.PI) : double.NaN;
        bool byAntennas = _count == 0 || _wayByAntennas;
        return new RollTurnWay(
            _count > 0 ? _mean : double.NaN,
            _count > 1 ? Math.Sqrt(_m2 / (_count - 1)) : double.NaN,
            _count,
            byAntennas ? headings : double.NaN,
            _count > 0 ? _latSum / _count : double.NaN,
            _count > 0 ? WrapLongitude(_lon0 + _lonSum / _count) : double.NaN)
        { ImuHeadingDeg = byAntennas ? double.NaN : headings };
    }

    // b to a, -180 to 180
    private static double AngleDiff(double a, double b)
    {
        double d = (a - b) % 360;
        if (d > 180) d -= 360;
        if (d < -180) d += 360;
        return d;
    }

    private static double Normalize(double deg) => ((deg % 360) + 360) % 360;

    // -180 to 180: a longitude, or the shortest difference between two (across ±180, Sourcery on fork #651)
    private static double WrapLongitude(double deg) => Normalize(deg + 180) - 180;
}
