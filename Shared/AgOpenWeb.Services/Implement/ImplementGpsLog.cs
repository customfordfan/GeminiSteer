// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// Writes every implement fix beside the tractor's to a file of the day (fork only):
/// <c>&lt;data folder&gt;/ImplementGps/ImplementGps_yyyy-MM-dd.csv</c>, one row per fix, numbers with a point. The rows
/// are made on the host loop and written on a worker of their own, so a slow disk never holds the loop up; a row that
/// can't be written is dropped and counted (<see cref="Dropped"/>), and one counts as written only once it is flushed
/// to the file. A day's file stops at <see cref="DefaultMaxFileBytes"/> (a receiver's own 10 a second make about
/// 250 MB in 24 h): the app never deletes these files, and a flood must not fill the tablet. A day's file begun by a
/// build with other columns is left as it is: the rows go to <c>ImplementGps_yyyy-MM-dd_2.csv</c>, so every file has
/// one set of columns.
/// </summary>
public sealed class ImplementGpsLog : IDisposable
{
    public const string FolderName = "ImplementGps";
    /// <summary>What a day's file is called, before its date.</summary>
    public const string FieldPrefix = "ImplementGps_";
    /// <summary>The same for a day driven on the app's simulator: a file of its own, which nothing that reads the field's
    /// days (the field trials, a report's day logs) takes for one.</summary>
    public const string SimulatorPrefix = "SimulatorImplementGps_";
    public const long DefaultMaxFileBytes = 512L * 1024 * 1024;
    private const int QueueSize = 3000;   // 5 minutes at 10 Hz

    /// <summary>The columns. The tractor's are what the app's model used; the implement's are as its GPS sent them, then
    /// solved (<c>ImplementGpsGeometry.Solve</c>). Plane positions in metres, headings in degrees (0 north, clockwise),
    /// across and along in centimetres (+ right of, + ahead of the model's working centre). <c>no_pose</c> says why
    /// the solved columns are empty; the tractor's are empty with no tractor fix at all. <c>impl_work_input</c> is the
    /// implement board's WORK input as sent: 1 closed to ground, 0 open, empty when its firmware does not send it.
    /// <c>tractor_checks</c> is what the fix checks made of the tractor's fix: <c>ok</c>, or <c>old_corrections</c>
    /// (turned down for their age alone: kept, and no slip taken from it). New columns go at the end.</summary>
    public const string Header =
        "tablet_utc,tractor_time,implement_time,paired,time_diff_s," +
        "impl_sentence,impl_fix,impl_sats,impl_hdop,impl_age,impl_lat,impl_lon,impl_alt,impl_speed_kmh," +
        "impl_receiver_heading,impl_roll_raw,impl_roll_used," +
        "antenna_e,antenna_n,centre_e,centre_n,impl_heading,work_e,work_n," +
        "model_work_e,model_work_n,model_heading,across_cm,along_cm,heading_diff,receiver_heading_diff," +
        "pin_e,pin_n,pivot_e,pivot_n,tractor_heading,tractor_speed_kmh,tractor_roll,steer_angle,xte_cm,autosteer,pass," +
        "behind_pin,antenna_height,antenna_right,tractor_fix,tractor_rtk_hold_m,no_pose,impl_work_input," +
        "tow_between,tank_to_hitch,antenna_behind_hitch,hitch_e,hitch_n,tank_heading," +
        "impl_xte_cm,impl_steer,impl_steer_est_cm,impl_steer_pred_cm,profiles,autosteer_off,told,tractor_checks";

    private readonly string _folder;
    private readonly long _maxFileBytes;
    // Wait, not DropWrite: with DropWrite a full queue drops the row and TryWrite still says yes, so nothing is counted
    private readonly Channel<(DateTime Utc, string? Row, bool Simulated)> _rows =
        Channel.CreateBounded<(DateTime, string?, bool)>(new BoundedChannelOptions(QueueSize) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly Task _writer;
    private long _written, _dropped;
    private volatile string? _path;
    private volatile string? _error;
    private volatile bool _closeAsked;

    public ImplementGpsLog(string dataFolder, long maxFileBytes = DefaultMaxFileBytes)
    {
        _folder = Path.Combine(dataFolder, FolderName);
        _maxFileBytes = maxFileBytes;
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>The file written to last; null before the first row.</summary>
    public string? CurrentPath => _path;
    /// <summary>That file inside the data folder (<c>ImplementGps/ImplementGps_yyyy-MM-dd.csv</c>): what the screens
    /// show, so the tablet's own folders are not sent to every browser that looks on.</summary>
    public string? CurrentName => _path is { } p ? FolderName + "/" + Path.GetFileName(p) : null;
    /// <summary>Why rows are not written (the disk, or the day's file full); null once one is.</summary>
    public string? Error => _error;
    /// <summary>Rows flushed to the file.</summary>
    public long Written => Interlocked.Read(ref _written);
    /// <summary>Rows not written: the queue full, the file full, or the disk said no.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Queue one row (from <see cref="Row"/>). Never waits. <paramref name="simulated"/>: the app's simulator's
    /// implement, written to a file of its own (<see cref="SimulatorPrefix"/>).</summary>
    public void Add(DateTime utc, string row, bool simulated = false)
    {
        if (!_rows.Writer.TryWrite((utc, row, simulated))) Interlocked.Increment(ref _dropped);
    }

    /// <summary>Close the day's file once what is queued is written (the listener was switched off), without waiting:
    /// the host loop calls this. The next row opens it again.</summary>
    public void CloseFile()
    {
        _closeAsked = true;
        _rows.Writer.TryWrite((default, null, false));   // only wakes the writer; with the queue full it is awake already
    }

    private async Task WriteLoopAsync()
    {
        StreamWriter? w = null;
        string? openDay = null;
        long size = 0;
        int unflushed = 0;
        bool full = false;
        int newLine = Environment.NewLine.Length;

        // closes the file; what was not yet flushed counts as written only if the close flushed it
        void Close()
        {
            if (w == null) return;
            try
            {
                w.Dispose();
                Interlocked.Add(ref _written, unflushed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Add(ref _dropped, unflushed);
                _error = ex.Message;
            }
            w = null; openDay = null; unflushed = 0;
        }

        try
        {
            while (await _rows.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_rows.Reader.TryRead(out var item))
                {
                    if (item.Row == null) continue;   // CloseFile's wake-up
                    try
                    {
                        // the day the row was made, on the tablet's own calendar: one file per working day
                        string day = (item.Simulated ? SimulatorPrefix : FieldPrefix)
                            + item.Utc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        if (day != openDay)
                        {
                            Close();
                            Directory.CreateDirectory(_folder);
                            string path = FileOfDay(day);
                            var info = new FileInfo(path);
                            size = info.Exists ? info.Length : 0;
                            w = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read),
                                new UTF8Encoding(false));
                            if (size == 0)
                            {
                                w.WriteLine(Header);
                                size += Header.Length + newLine;
                            }
                            openDay = day;
                            _path = path;
                            full = false;
                        }
                        int length = Encoding.UTF8.GetByteCount(item.Row) + newLine;
                        if (size + length > _maxFileBytes)
                        {
                            Interlocked.Increment(ref _dropped);
                            full = true;
                            _error = string.Create(CultureInfo.InvariantCulture,
                                $"The day's file is full ({_maxFileBytes / (1024 * 1024)} MB): rows are not written");
                            continue;
                        }
                        w!.WriteLine(item.Row);
                        size += length;
                        unflushed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Interlocked.Add(ref _dropped, unflushed + 1);
                        unflushed = 0;
                        _error = ex.Message;
                        try { w?.Dispose(); } catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException) { }
                        w = null; openDay = null;
                    }
                }
                if (_closeAsked)
                {
                    _closeAsked = false;
                    Close();
                    continue;
                }
                if (w == null || unflushed == 0) continue;
                try
                {
                    w.Flush();
                    Interlocked.Add(ref _written, unflushed);
                    unflushed = 0;
                    if (!full) _error = null;   // a full file stays said
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Add(ref _dropped, unflushed);
                    unflushed = 0;
                    _error = ex.Message;
                    try { w.Dispose(); } catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException) { }
                    w = null; openDay = null;
                }
            }
        }
        finally
        {
            Close();
        }
    }

    /// <summary>The day's file: <c>ImplementGps_yyyy-MM-dd.csv</c>, or <c>..._2.csv</c>, <c>_3</c> and on when the one
    /// before it was begun with other columns (another build's: a row under the wrong names is worse than a second
    /// file). Every one is looked at, the last too: a build of other columns makes one file a day.</summary>
    private string FileOfDay(string day)
    {
        string path = Path.Combine(_folder, day + ".csv");
        for (int k = 2; HasOtherColumns(path); k++)
            path = Path.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"{day}_{k}.csv"));
        return path;
    }

    // a file with rows in it whose first line is not this build's columns
    private static bool HasOtherColumns(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0) return false;
        using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return r.ReadLine() != Header;
    }

    /// <summary>One row for <see cref="Header"/>. <paramref name="trial"/>: the field trial's columns (phase 10 of the
    /// plan for steering a passive implement), all empty by default.</summary>
    public static string Row(DateTime utc, in ImplementGpsSample s, in ImplementGpsFitting f, ImplementTrialColumns? trialColumns = null)
    {
        var trial = trialColumns ?? ImplementTrialColumns.None;
        var inv = CultureInfo.InvariantCulture;
        var b = new StringBuilder(480);
        var t = s.Tractor;
        var x = s.Fix;
        void N(double v, string fmt) { b.Append(','); if (double.IsFinite(v)) b.Append(v.ToString(fmt, inv)); }
        void Deg(double rad) => N(rad * 180.0 / Math.PI, "0.000");
        b.Append(utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", inv));
        b.Append(','); b.Append(Time(t.TimeCentiseconds));
        b.Append(','); b.Append(Time(x.TimeCentiseconds));
        b.Append(','); b.Append(s.Paired ? '1' : '0');
        // implement time less tractor time; empty when one of them carries none (the simulator, no tractor fix)
        N(t.TimeCentiseconds >= 0 && x.TimeCentiseconds >= 0 ? s.TimeDiffCentiseconds / 100.0 : double.NaN, "0.00");
        b.Append(','); b.Append(x.IsPaogi ? "PAOGI" : "PANDA");
        b.Append(','); b.Append(x.FixQuality.ToString(inv));
        b.Append(','); b.Append(x.Satellites.ToString(inv));
        N(x.Hdop, "0.0#"); N(x.Age, "0.0#");
        N(x.Latitude, "0.000000000"); N(x.Longitude, "0.000000000"); N(x.Altitude, "0.000");
        N(x.SpeedKnots * 1.852, "0.00");
        N(x.Heading, "0.00"); N(x.Roll, "0.00"); N(s.RollUsed, "0.00");
        N(s.AntennaE, "0.000"); N(s.AntennaN, "0.000");
        if (s.Pose is { } p)
        {
            N(p.CentreE, "0.000"); N(p.CentreN, "0.000"); Deg(p.HeadingRad);
            N(p.WorkE, "0.000"); N(p.WorkN, "0.000");
        }
        else b.Append(",,,,,");
        N(t.ModelWorkE, "0.000"); N(t.ModelWorkN, "0.000"); Deg(t.ModelHeadingRad);
        if (s.Pose is { } q)
        {
            N(q.AcrossM * 100, "0.0"); N(q.AlongM * 100, "0.0"); N(q.HeadingDiffDeg, "0.000"); N(q.ReceiverHeadingDiffDeg, "0.00");
        }
        else b.Append(",,,,");
        N(t.PinE, "0.000"); N(t.PinN, "0.000"); N(t.PivotE, "0.000"); N(t.PivotN, "0.000"); Deg(t.HeadingRad);
        N(t.SpeedKmh, "0.00"); N(t.RollDeg, "0.00"); N(t.SteerDeg, "0.00"); N(t.CrossTrackM * 100, "0.0");
        b.Append(','); if (t.FixQuality >= 0) b.Append(t.AutoSteer ? '1' : '0');
        b.Append(','); b.Append(Csv(t.Pass));
        N(f.BehindPin, "0.000"); N(f.AntennaHeight, "0.000"); N(f.AntennaRight, "0.000");
        b.Append(','); if (t.FixQuality >= 0) b.Append(t.FixQuality.ToString(inv));
        N(t.RtkHoldM, "0.000");
        b.Append(','); b.Append(NoPoseName(s.NoPose));
        b.Append(',');
        if (x.WorkInput != ImplementWorkInput.Unknown) b.Append(x.WorkInput == ImplementWorkInput.Closed ? '1' : '0');
        // a tow-between tool: its two measures, so the file can be solved again, and the cart's hitch found
        b.Append(','); b.Append(f.TowBetween ? '1' : '0');
        if (f.TowBetween) { N(f.TankToHitch, "0.000"); N(f.AntennaBehindHitch, "0.000"); }
        else b.Append(",,");
        if (s.Pose is { } h && double.IsFinite(h.HitchE))
        {
            N(h.HitchE, "0.000"); N(h.HitchN, "0.000"); Deg(h.TankHeadingRad);
        }
        else b.Append(",,,");
        // the field trial's columns: the implement's working point against its pass, whatever steers (the receiver's
        // measure, not the planner's), the steering for the implement and what the app said
        N(s.Pose is { } q2 ? PassLateral.RightOf(t.ToolPass, q2.WorkE, q2.WorkN, t.HeadingRad) * 100 : double.NaN, "0.0");
        b.Append(','); b.Append(trial.Steer ?? "");
        N(trial.EstimatedM * 100, "0.0"); N(trial.PredictedM * 100, "0.0");
        b.Append(','); b.Append(Csv(trial.Profiles ?? ""));
        b.Append(','); b.Append(Csv(trial.AutoSteerOff ?? ""));
        b.Append(','); b.Append(Csv(trial.Told ?? ""));
        // what the fix checks made of the tractor's fix: ok, or old_corrections (turned down for their age alone)
        b.Append(','); if (t.FixQuality >= 0) b.Append(t.OldCorrections ? "old_corrections" : "ok");
        return b.ToString();
    }

    /// <summary>The reason as the file and the screens name it; empty with a pose.</summary>
    public static string NoPoseName(ImplementGpsNoPose why) => why switch
    {
        ImplementGpsNoPose.NoTractor => "no_tractor_fix",
        ImplementGpsNoPose.TractorStale => "tractor_fix_missing",
        ImplementGpsNoPose.NoFix => "no_fix",
        ImplementGpsNoPose.NoPlane => "no_plane",
        ImplementGpsNoPose.NotTrailed => "not_trailing",
        ImplementGpsNoPose.AntennaOnPin => "antenna_on_pin",
        ImplementGpsNoPose.NotRtk => "not_rtk",
        ImplementGpsNoPose.AntennaNotPlaced => "antenna_not_placed",
        ImplementGpsNoPose.ChainApart => "chain_apart",
        _ => "",
    };

    // hundredths of a second of the day -> hh:mm:ss.ss; empty with none
    private static string Time(int cs)
    {
        if (cs < 0) return "";
        int h = cs / 360000, m = cs / 6000 % 60, sec = cs / 100 % 60, hund = cs % 100;
        return string.Create(CultureInfo.InvariantCulture, $"{h:00}:{m:00}:{sec:00}.{hund:00}");
    }

    private static string Csv(string? v) =>
        string.IsNullOrEmpty(v) ? "" : v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? v : "\"" + v.Replace("\"", "\"\"") + "\"";

    /// <summary>Writes what is queued and closes the file, waiting up to 2 s for it: for the app going down and for
    /// tests, never on the host loop (that one calls <see cref="CloseFile"/>).</summary>
    public void Dispose() => Close(TimeSpan.FromSeconds(2));

    /// <summary>As <see cref="Dispose"/>, waiting up to <paramref name="wait"/>; true once the file is written and
    /// closed. For tests, which read the file next (Sourcery on fork #477: 2 s is not always enough on a busy machine).</summary>
    public bool Close(TimeSpan wait)
    {
        _rows.Writer.TryComplete();
        try { return _writer.Wait(wait); } catch (AggregateException) { return true; }
    }
}

/// <summary>
/// The implement GPS file's field trial columns (phase 10 of the plan for steering a passive implement): what a day in
/// the field is judged by afterwards, whatever steered.
/// </summary>
/// <param name="Steer">The steering for the implement: <c>off</c> (the setting off: tractor-only), <c>on</c> (on, not
/// steering now: AutoSteer off, settling, a turn), <c>steering</c>; empty with no steering for the implement at all.</param>
/// <param name="EstimatedM">The steering's own estimate of the working point right of its line, metres (NaN: none).</param>
/// <param name="PredictedM">The largest the steering's plan expected over its horizon, metres (NaN: none).</param>
/// <param name="Profiles">The vehicle and tool profiles in use, <c>vehicle+tool</c>.</param>
/// <param name="AutoSteerOff">Why the GPS cycle took AutoSteer off since the row before (its words), or null.</param>
/// <param name="Told">What the operator was told since the row before (the log's <c>[Screen]</c> lines, joined by
/// " | "), or null.</param>
public readonly record struct ImplementTrialColumns(string? Steer, double EstimatedM, double PredictedM, string? Profiles,
    string? AutoSteerOff, string? Told)
{
    public static ImplementTrialColumns None => new(null, double.NaN, double.NaN, null, null, null);
}
