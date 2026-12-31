// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Services.Simulation;

/// <summary>
/// The implement's GPS for the simulator with the realistic simulation off, as in a test rig (fork only; T, 11 Dec 2026: "it says no implement
/// GPS when I try to engage AutoSteer in the simulator"). Only the realistic simulation sent the implement board's
/// sentences, so with the box unticked steering for the implement had no implement fix and took AutoSteer off as soon as it
/// went on. With Network IO › Implement GPS on, this follows the implement of the profiles behind the simulated tractor
/// with the app's own chain (<see cref="ChainModel"/>, from <see cref="ProfileChain.From"/>: a trailed, tow-between or
/// mounted implement, its antenna where Network IO says it is) on firm level ground with no slip, and gives the board's <c>$PANDA</c> ten
/// times a second of the simulated time. The tractor's place and heading are the simulator's at every step; only the
/// trailed bodies are the model's.
///
/// <para>Thread: the simulator's (the host loop, which ticks it). Nothing allocated per step but the sentence, one
/// string at 10 Hz, and the chain when the profiles change.</para>
/// </summary>
public sealed class SimulatedImplementGps
{
    /// <summary>A step further than this from where the tractor was (metres: moved by hand, reset) puts the implement
    /// straight behind it again.</summary>
    public const double JumpM = 5;

    /// <summary>No slip: CSim's tractor does not slide, and its implement follows as a trailer on firm level ground. (With
    /// the model's own slips the implement slid in a bend where the tractor did not, which no field does.)</summary>
    private static readonly ChainSlips Slips = new(ChainSlipCoefficients.None, ChainSlipCoefficients.None, ChainSlipCoefficients.None);
    private readonly ConfigurationStore _config;
    private readonly StringBuilder _sentence = new(128);
    private LocalPlane? _plane;
    private ChainGeometry? _geometry;
    private int _stamp;
    private ChainState _s;
    private bool _placed;
    private double _sinceS;

    public SimulatedImplementGps(ConfigurationStore config) => _config = config;

    /// <summary>The next step puts the implement straight behind the tractor.</summary>
    public void Unplace() => _placed = false;

    /// <summary>The implement antenna's place on the plane after the last step (NaN before one): for the tests.</summary>
    public (double E, double N, double Heading) Antenna { get; private set; } = (double.NaN, double.NaN, double.NaN);

    /// <summary>The implement's working centre on the plane after the last step (NaN before one): for the tests.</summary>
    public (double E, double N) Working { get; private set; } = (double.NaN, double.NaN);

    /// <summary>The plane the implement is followed on (null before the first step).</summary>
    public LocalPlane? Plane => _plane;

    /// <summary>
    /// <paramref name="dtSeconds"/> of driving that brought the tractor's rear axle to <paramref name="pivot"/> facing
    /// <paramref name="headingRadians"/>, at <paramref name="speedMs"/> (negative in reverse) with its wheels at
    /// <paramref name="wheelDeg"/>. Returns the board's sentence when one is due, else null (and always null with
    /// Implement GPS off). One due with <paramref name="maySend"/> false waits for the next step that may send.
    /// </summary>
    public string? Step(Wgs84 pivot, double headingRadians, double speedMs, double wheelDeg, double dtSeconds, double antennaAltitude,
        bool maySend = true)
    {
        var c = _config.Connections;
        if (!c.ImplementGpsEnabled) { _placed = false; return null; }
        if (!double.IsFinite(headingRadians)) return null;
        if (!double.IsFinite(speedMs)) speedMs = 0;
        if (!double.IsFinite(wheelDeg)) wheelDeg = 0;
        if (!double.IsFinite(dtSeconds) || dtSeconds < 0) dtSeconds = 0;

        var v = _config.Vehicle; var t = _config.Tool; var g = _config.Guidance;
        int stamp = ProfileChain.Stamp(v, t, c, g, _config.AutoSteer, null);
        if (_geometry is null || stamp != _stamp)
        {
            _geometry = ProfileChain.From(v, t, c, g, _config.AutoSteer).Geometry;
            // a trailed implement's antenna not measured: at its axle, as the realistic simulation puts it. At 0 it stood
            // on the pin, where no heading can be taken from it, and the implement never had a place.
            if (_geometry is { Kind: ChainKind.Trailed or ChainKind.TowBetween, ImplementAntenna: { Behind: <= 0 } antenna })
                _geometry = _geometry with { ImplementAntenna = antenna with { Behind = _geometry.ToolToAxle } };
            _stamp = stamp;
            _placed = false;
        }

        if (_plane is null)
        {
            double lat = Math.Round(pivot.Latitude, 2), lon = Math.Round(pivot.Longitude, 2);
            _plane = new LocalPlane(new Wgs84(lat, lon), new SharedFieldProperties());
            _placed = false;
        }
        var p = _plane.ConvertWgs84ToGeoCoord(pivot);
        if (Math.Abs(p.Easting) > RealisticSimulation.ReanchorM || Math.Abs(p.Northing) > RealisticSimulation.ReanchorM)
        {
            double lat = Math.Round(pivot.Latitude, 2), lon = Math.Round(pivot.Longitude, 2);
            _plane = new LocalPlane(new Wgs84(lat, lon), new SharedFieldProperties());
            p = _plane.ConvertWgs84ToGeoCoord(pivot);
            _placed = false;
        }

        if (_placed && Math.Sqrt((p.Easting - _s.E) * (p.Easting - _s.E) + (p.Northing - _s.N) * (p.Northing - _s.N)) > JumpM + Math.Abs(speedMs) * dtSeconds)
            _placed = false;
        if (!_placed)
        {
            _s = new ChainState { E = p.Easting, N = p.Northing, Heading = headingRadians, Psi1 = headingRadians, Psi2 = headingRadians, Eta = 1 };
            _placed = true;
            _sinceS = 0;
        }
        else
        {
            // the bodies follow the pin as the tractor drove the step; the tractor is then put where the simulator has it
            _s.Speed = speedMs; _s.WheelDeg = wheelDeg; _s.Eta = 1;
            ChainModel.Step(ref _s, _geometry, Slips, dtSeconds);
            _s.E = p.Easting; _s.N = p.Northing; _s.Heading = headingRadians;
        }

        Antenna = ChainModel.ImplementAntennaGround(_s, _geometry);
        var w = ChainModel.WorkingPoint(_s, _geometry);
        Working = (w.E, w.N);
        _sinceS += dtSeconds;
        if (_sinceS + 1e-9 < RealisticSimulation.ImplementPeriodS || !maySend) return null;
        _sinceS %= RealisticSimulation.ImplementPeriodS;
        var (ae, an, ah) = Antenna;
        if (!double.IsFinite(ae) || !double.IsFinite(an)) return null;
        var ll = _plane.ConvertGeoCoordToWgs84(new GeoCoord(an, ae));
        // level ground: the implement's antenna as high over it as Network IO says, the ground where the tractor's is
        double up = antennaAltitude - v.AntennaHeight + (double.IsFinite(c.ImplementGpsAntennaHeight) ? c.ImplementGpsAntennaHeight : 0);
        // a board with an IMU, as the realistic one: level ground, roll 0, so the roll gauge has the implement's bar
        // (T, 12 Dec 2026: with no IMU heading the app reads no roll and there was none)
        return Panda(_sentence, ll, up, speedMs, 0, speedMs > 0, c, double.IsFinite(ah) ? ah * 180 / Math.PI : double.NaN);
    }

    /// <summary>The implement board's <c>$PANDA</c> (no time in it: the simulator's clock goes beside it,
    /// <see cref="GpsSimulationService.ImplementSentence"/>; W1 in work). With <paramref name="imuHeadingDeg"/> a board with an IMU: its heading
    /// and its roll, with the operator's roll settings undone, so the app's roll used is the implement's own. Without one
    /// (NaN) a board with no IMU: heading 65535, and the app reads no roll from it (as from the AiO firmware, whose roll
    /// field means nothing without an IMU), so the steering borrows the tractor's.</summary>
    internal static string Panda(StringBuilder sb, Wgs84 ll, double up, double speedMs, double rollDeg, bool inWork, ConnectionConfig c,
        double imuHeadingDeg = double.NaN)
    {
        double roll = rollDeg + c.ImplementGpsRollZero;
        if (c.ImplementGpsRollInvert) roll = -roll;
        var ci = CultureInfo.InvariantCulture;
        sb.Clear();
        sb.Append("$PANDA,,");
        Degrees(sb, Math.Abs(ll.Latitude), 2).Append(',').Append(ll.Latitude >= 0 ? 'N' : 'S').Append(',');
        Degrees(sb, Math.Abs(ll.Longitude), 3).Append(',').Append(ll.Longitude >= 0 ? 'E' : 'W').Append(',');
        sb.Append("4,14,0.7,").Append(up.ToString("0.000", ci)).Append(",1.0,");
        sb.Append((Math.Abs(speedMs) / 0.514444).ToString("0.000", ci)).Append(',');
        if (double.IsFinite(imuHeadingDeg))
        {
            int tenths = (int)Math.Round(imuHeadingDeg * 10) % 3600;
            sb.Append((tenths < 0 ? tenths + 3600 : tenths).ToString(ci)).Append(',');
        }
        else sb.Append("65535,");
        sb.Append(((int)Math.Round(roll * 10)).ToString(ci)).Append(",,,").Append(inWork ? "W1" : "W0");
        byte sum = 0;
        for (int i = 1; i < sb.Length; i++) sum ^= (byte)sb[i];
        sb.Append('*').Append(sum.ToString("X2", ci));
        return sb.ToString();
    }

    private static StringBuilder Degrees(StringBuilder sb, double value, int degreeDigits)
    {
        int d = (int)value;
        double minutes = (value - d) * 60;
        return sb.Append(d.ToString(degreeDigits == 2 ? "00" : "000", CultureInfo.InvariantCulture))
            .Append(minutes.ToString("00.0000000", CultureInfo.InvariantCulture));
    }
}
