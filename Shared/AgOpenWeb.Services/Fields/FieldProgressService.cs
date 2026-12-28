// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using VehicleState = AgOpenWeb.Models.State.VehicleState;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Fields;

/// <summary>
/// How much of the field is still to paint and how long it will take (fork only): the field data card's
/// Remaining, Pace and Time left, the status bar's Done and Left, and the field card's <i>Unpainted in an area</i>.
/// <list type="bullet">
/// <item>The ground still to paint is counted on the coverage map inside the field's boundary, less its
/// obstacles (<see cref="ICoverageMapService.MeasureCoverage"/>), every <see cref="CountEverySeconds"/> s off the
/// host loop. The status bar's "Left" was the headland's area less every pass painted (headland passes, overlap and
/// paint outside the fence too), which went below 0: "Done 11.26 ha Left -14%" on Tapada da Casa (simulator,
/// 23 Nov 2026).</item>
/// <item>The time left is that ground at the job's own pace (<see cref="JobPace"/>, sampled every second), not at
/// the instant speed times the width, which jumped with every change of speed. The job keeps its pace
/// (<see cref="Models.Job.Job.WorkSeconds"/>, <see cref="Models.Job.Job.WorkPaintedSqM"/>), so a job opened again
/// goes on at its own pace.</item>
/// <item>An area selected on the map (<see cref="SetAreaSelection"/>) is counted with the field: its ground inside
/// the field, how much of that is still to paint and the time to paint it.</item>
/// <item>The field card's Work time and Sections on are the job's own too: the pace's seconds of work, and the
/// seconds with at least one section on (<see cref="ISectionControlService.IsAnySectionOn"/> at each sample), both
/// kept in the job (<see cref="Models.Job.Job.SectionsOnSeconds"/>). A tester asked for the time spent working
/// (5 Dec 2026). The pace is one job's: each sample looks at the job in use, and another one (or none) starts the
/// pace again from what that job has kept, so no job is given another's work (<see cref="_paceJob"/>). With no job
/// (a field opened without one) the pace and the two times are the work since the field opened, kept nowhere.
/// Deleting the applied area starts them again (<see cref="AppliedAreaDeleted"/>).</item>
/// <item>The field card's Session row is the ground painted for the first time and the work time since AgOpenWeb
/// was opened (<see cref="Session"/>, <see cref="SessionWorkTotals"/>): what each sample of the job's pace added to the
/// job's Actual and its work time (<see cref="JobPace.StepNewSqM"/>, <see cref="JobPace.StepWorkSeconds"/>; the ground
/// kept within what the strips added, <see cref="JobPace.StepWorkedSqM"/>, as the card keeps Actual within Worked), over
/// every field and job, kept nowhere, so it starts from nothing at each start of the app. A field closing, another job and
/// a deletion of the applied area leave it as it is; each keeps the job's ground so far within the job's own strips
/// (<see cref="SessionWorkTotals.NextJob"/>). A tester asked for a count of the area and time worked that
/// starts again each time the app is opened (12 Dec 2026).</item>
/// </list>
///
/// <para>A service of its own (it was the view model's part <c>MainViewModel.FieldProgress.cs</c> until the rules of
/// the MainViewModel refactor came to the fork). Registered in <c>BackendServices</c> and given the three parts of the
/// application's state it reads, not the whole state (a service takes none, <c>ThreadingModelTests</c>): the field's
/// boundary (<see cref="FieldState"/>), the tractor's speed and place (<see cref="VehicleState"/>) and the area
/// selected (<see cref="FieldToolsState"/>, which the Scene draws). The view model keeps one field and two lines: its
/// field session's open step calls <see cref="Open"/> once the coverage is loaded, its close step <see cref="Close"/>
/// with the autosave. <c>RemoteServerWiring</c> takes the service from the container for the field card's numbers and
/// for <c>area.select</c> / <c>area.clear</c>; <c>WebBackend.StopServices</c> calls <see cref="Stop"/>.</para>
///
/// <para><b>Thread.</b> The host loop owns its state: <see cref="Open"/>, <see cref="Close"/>,
/// <see cref="SetAreaSelection"/>, <see cref="AppliedAreaDeleted"/>, its timer (<see cref="Tick"/>) and the two test hooks
/// (<see cref="SampleJobPace"/>, <see cref="CountNow"/>) run there, and debug and test builds fail a call from another
/// thread (<see cref="OwnerThread"/>). Everything it reads of the application's state (the tractor's speed and place,
/// the boundary, the implement's width) is read there too. The count itself runs on a worker task, one at a time, on
/// rings and a selection copied for it; it writes its numbers and the host loop takes them back (another field, another
/// selection) under one lock, so a count that ends as the field closes never shows as the next field's. The numbers
/// (<see cref="FieldInsideSqM"/> and the rest) are read by the web server's threads for the Status frame: each is one
/// double, read whole, the job's pace, its two times and the speed times the width too, and the session's totals one object
/// put in place whole (the host loop writes them after each sample;
/// <see cref="JobPace"/> itself is the host loop's alone). What a sample leaves in the job is one object put in its
/// place in one write (<see cref="Models.Job.Job.Work"/>): the coverage autosave writes job.json from a worker
/// thread and takes that object once. <see cref="Stop"/> may come from any thread: it waits for a
/// tick already at work, and after it nothing is sampled, counted or started again by this backend.</para>
/// </summary>
public sealed class FieldProgressService
{
    /// <summary>The field is counted every this many seconds.</summary>
    public const int CountEverySeconds = 3;

    /// <summary>The tractor counts as on the field within this distance of its outer boundary (a turn can take the
    /// pivot a little out).</summary>
    public const double PaceFieldReachM = 30;

    /// <summary>A selection has at most this many corners (one tapped on the map has a few dozen).</summary>
    public const int MaxSelectionCorners = 1000;

    /// <summary>A selection reaches at most this far east to west and north to south, m: no area on a field is
    /// larger. A field with no boundary does not keep it to the field, and its count went over every 0.1 m row of
    /// it: one billions of metres tall held the counting thread for good (Sourcery on fork #327).</summary>
    public const double MaxSelectionSpanM = 20_000;

    /// <summary>Faster than this the instant rate (speed times the width) stands in for a pace the job doesn't have
    /// yet (AgOpenGPS: no estimate below 2 km/h).</summary>
    private const double InstantRateMinMps = 2 / 3.6;

    private readonly ICoverageMapService _coverage;
    private readonly IJobService _jobs;
    private readonly ISectionControlService _sections;
    private readonly ConfigurationStore _config;
    private readonly FieldState _field;
    private readonly VehicleState _vehicle;
    private readonly FieldToolsState _tools;
    private readonly IUiDispatcher _dispatcher;
    private readonly IUiTimerFactory _timers;
    private readonly ILogger<FieldProgressService> _logger;

    /// <summary>The most samples a second, whatever the motion clock's rate (the simulator's time-lapse is 10).</summary>
    private const double MaxSamplesPerSecond = 20;

    private readonly JobPace _jobPace = new();
    // The job the pace is of (none: a field opened without a job). The host loop's: looked at at each sample, so
    // another job in use never gets this one's work, nor has what it kept written over by it.
    private Models.Job.Job? _paceJob;
    // A tick's work against Stop: Stop waits for a tick already at work, and no tick works after it.
    private readonly object _tickGate = new();
    // A count's result against what puts it out of date (another field, another selection, the backend stopped):
    // the check and the write are one step, and so are the change and the numbers taken back.
    private readonly object _publishGate = new();
    private IUiTimer? _timer;           // made at the first Open and kept: the dispatcher keeps every timer it makes
    private volatile bool _stopped;     // the backend stopped: nothing is started again
    private bool _open;                 // a field is open with its coverage loaded
    private double _timerScale = 1;     // the motion clock's rate the timer's interval was set for
    private double _lastCountAt = double.NaN; // when the last count was due, real seconds; NaN before the first
    private int _countInFlight;         // 1 while a count runs (Interlocked)
    private int _generation;            // a count started before the last Open/Close or deletion is dropped (_publishGate)
    private Vec2[]? _selection;         // the area selected, as the count takes it (_publishGate)
    private bool _countPending;
    private double _fieldInsideSqM = double.NaN;
    private double _fieldPaintedSqM = double.NaN;
    private double _selectionInsideSqM = double.NaN;
    private double _selectionPaintedSqM = double.NaN;
    private double _paceSqMPerSecond = double.NaN; // the job's pace after its last sample, for the other threads
    private double _workSeconds = double.NaN;       // and its work time and time with a section on
    private double _sectionsOnSeconds = double.NaN;
    private double _instantSqMPerSecond;           // the speed times the width at the last sample, for the other threads
    private SessionWorkTotals _session = SessionWorkTotals.None; // since the app opened; replaced whole, for the other threads

    public FieldProgressService(
        ICoverageMapService coverage,
        IJobService jobs,
        ISectionControlService sections,
        ConfigurationStore config,
        FieldState field,
        VehicleState vehicle,
        FieldToolsState tools,
        IUiDispatcher dispatcher,
        IUiTimerFactory timers,
        ILogger<FieldProgressService> logger)
    {
        _coverage = coverage;
        _jobs = jobs;
        _sections = sections;
        _config = config;
        _field = field;
        _vehicle = vehicle;
        _tools = tools;
        _dispatcher = dispatcher;
        _timers = timers;
        _logger = logger;
    }

    /// <summary>Ground inside the field (boundary less obstacles) at the last count, m²; NaN before the first count
    /// and with no boundary.</summary>
    public double FieldInsideSqM => Volatile.Read(ref _fieldInsideSqM);

    /// <summary>Of that, the ground painted, m².</summary>
    public double FieldPaintedSqM => Volatile.Read(ref _fieldPaintedSqM);

    /// <summary>The ground inside the field still to paint, m²; NaN when not counted.</summary>
    public double FieldUnpaintedSqM => Unpainted(FieldInsideSqM, FieldPaintedSqM);

    /// <summary>The area selected on the map: its ground inside the field (less the obstacles), m²; NaN with no
    /// selection or before its first count.</summary>
    public double SelectionInsideSqM => Volatile.Read(ref _selectionInsideSqM);

    /// <summary>Of that, the ground still to paint, m².</summary>
    public double SelectionUnpaintedSqM => Unpainted(SelectionInsideSqM, Volatile.Read(ref _selectionPaintedSqM));

    /// <summary>The job's pace, ha/h; NaN until it has <see cref="JobPace.MinWorkSeconds"/> of work.</summary>
    public double JobPaceHaPerHour => Volatile.Read(ref _paceSqMPerSecond) * 3600 / 10000;

    /// <summary>The job's time of work so far, seconds (moving on or near the field, turns included: the pace's own
    /// hours); NaN with no field open.</summary>
    public double JobWorkSeconds => Volatile.Read(ref _workSeconds);

    /// <summary>The job's time with at least one section on so far, seconds; NaN with no field open.</summary>
    public double JobSectionsOnSeconds => Volatile.Read(ref _sectionsOnSeconds);

    /// <summary>The work and the ground painted since AgOpenWeb was opened, over every field and job (the field card's
    /// Session row): one object, read whole.</summary>
    public SessionWorkTotals Session => Volatile.Read(ref _session);

    /// <summary>The time to paint what is left of the field, seconds: at the job's pace, or before it has one at the
    /// speed times the whole implement; NaN with no boundary or nothing to go on.</summary>
    public double FieldTimeLeftSeconds =>
        JobPace.TimeLeftSeconds(FieldUnpaintedSqM, Volatile.Read(ref _paceSqMPerSecond), Volatile.Read(ref _instantSqMPerSecond));

    /// <summary>The time to paint what is left of the selection, seconds, as <see cref="FieldTimeLeftSeconds"/>.</summary>
    public double SelectionTimeLeftSeconds =>
        JobPace.TimeLeftSeconds(SelectionUnpaintedSqM, Volatile.Read(ref _paceSqMPerSecond), Volatile.Read(ref _instantSqMPerSecond));

    private static double Unpainted(double inside, double painted) =>
        double.IsFinite(inside) && double.IsFinite(painted) ? Math.Max(0, inside - painted) : double.NaN;

    /// <summary>The speed times the whole implement, m²/s, above walking pace; else 0. The host loop's: the tractor's
    /// speed and the implement's sections are its own, so the other threads get the number of the last sample
    /// (<see cref="_instantSqMPerSecond"/>), not a read of their own.</summary>
    private double InstantSqMPerSecond()
    {
        double speed = Math.Abs(_vehicle.Speed);
        return speed > InstantRateMinMps ? speed * Math.Max(0, _config.ActualToolWidth) : 0;
    }

    /// <summary>A field is open with its coverage loaded: start counting it and timing its job, which goes on from
    /// the pace it kept. The view model's field session calls it next to the coverage autosave.</summary>
    public void Open()
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        _paceJob = _jobs.ActiveJob;
        SessionNextJob();
        _jobPace.Start(_paceJob);
        PublishPace();
        _lastCountAt = double.NaN;
        Forget();
        lock (_tickGate)
        {
            if (_stopped) return; // the backend stopped as the field opened: no timer is started after it
            _open = true;
            // One timer for every field: the dispatcher keeps each timer it makes until the backend goes, so a new
            // one per field was one more left behind at every field opened.
            if (_timer == null)
            {
                _timer = _timers.Create();
                _timer.Tick += OnTimerTick;
            }
            _timerScale = MotionClock.Scale;
            _timer.Interval = IntervalFor(_timerScale);
            _timer.Start();
        }
    }

    /// <summary>The field closes: the timer stops and the numbers go back to unknown. Called where the coverage
    /// autosave stops.</summary>
    public void Close()
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        lock (_tickGate)
        {
            _open = false;
            _timer?.Stop(); // kept for the next field
        }
        Forget();
        _paceJob = null;
        SessionNextJob();
        _jobPace.Start(0, 0);
        Volatile.Write(ref _paceSqMPerSecond, double.NaN);
        Volatile.Write(ref _workSeconds, double.NaN);
        Volatile.Write(ref _sectionsOnSeconds, double.NaN);
        Volatile.Write(ref _instantSqMPerSecond, 0);
    }

    /// <summary>The pace, the job's two times and the speed times the width as the last sample left them, for the
    /// other threads.</summary>
    private void PublishPace()
    {
        Volatile.Write(ref _paceSqMPerSecond, _jobPace.PaceSqMPerSecond);
        Volatile.Write(ref _workSeconds, _jobPace.WorkSeconds);
        Volatile.Write(ref _sectionsOnSeconds, _jobPace.SectionsOnSeconds);
        Volatile.Write(ref _instantSqMPerSecond, InstantSqMPerSecond());
    }

    /// <summary>The backend stops (<c>WebBackend.StopServices</c>). Any thread: it waits for a tick already at work
    /// (a sample of the pace, a count started), and once it returns no tick samples or counts, no field opened starts
    /// the timer again, and a count still running is dropped.</summary>
    public void Stop()
    {
        _stopped = true;
        lock (_tickGate)
        {
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Tick -= OnTimerTick;
            }
        }
        lock (_publishGate) _generation++;
    }

    /// <summary>The timer's interval for the motion clock's rate: a sample for each second of that clock, so in the
    /// simulator's time-lapse the tractor's stops and its trips off the field are judged second by second, as at
    /// real time (a sample a real second was ten seconds judged by where it ended).</summary>
    private static TimeSpan IntervalFor(double scale) =>
        TimeSpan.FromSeconds(1 / Math.Clamp(double.IsFinite(scale) ? scale : 1, 1, MaxSamplesPerSecond));

    /// <summary>The counts back to unknown and the selection cleared (another field, or none): a count still running
    /// is dropped.</summary>
    private void Forget()
    {
        _countPending = false;
        _tools.AreaSelection = null;
        lock (_publishGate)
        {
            _generation++;
            _selection = null;
            Volatile.Write(ref _fieldInsideSqM, double.NaN);
            Volatile.Write(ref _fieldPaintedSqM, double.NaN);
            Volatile.Write(ref _selectionInsideSqM, double.NaN);
            Volatile.Write(ref _selectionPaintedSqM, double.NaN);
        }
    }

    /// <summary>Select an area on the map (its corners, field metres, three to <see cref="MaxSelectionCorners"/>, within
    /// <see cref="MaxSelectionSpanM"/>), or clear the selection (null, or fewer than three corners, or a corner not a
    /// number, or no field open: a selection that came as the field closed was drawn on a map with no field, Sourcery on
    /// fork #327). It is counted at once, or as soon as the count running ends.</summary>
    public void SetAreaSelection(IReadOnlyList<Vec2>? corners)
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        Vec2[]? selection = null;
        if (corners != null && corners.Count >= 3 && corners.Count <= MaxSelectionCorners)
        {
            selection = new Vec2[corners.Count];
            for (int i = 0; i < selection.Length; i++)
            {
                var c = corners[i];
                if (!double.IsFinite(c.Easting) || !double.IsFinite(c.Northing)) { selection = null; break; }
                selection[i] = c;
            }
        }
        if (selection != null && (!_open || !WithinSpan(selection))) selection = null;
        _tools.AreaSelection = selection;
        lock (_publishGate)
        {
            _selection = selection;
            Volatile.Write(ref _selectionInsideSqM, double.NaN);
            Volatile.Write(ref _selectionPaintedSqM, double.NaN);
        }
        if (selection != null && _open) StartCount();
    }

    private static bool WithinSpan(Vec2[] corners)
    {
        double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
        foreach (var c in corners)
        {
            minE = Math.Min(minE, c.Easting); maxE = Math.Max(maxE, c.Easting);
            minN = Math.Min(minN, c.Northing); maxN = Math.Max(maxN, c.Northing);
        }
        return maxE - minE <= MaxSelectionSpanM && maxN - minN <= MaxSelectionSpanM;
    }

    private void OnTimerTick(object? sender, EventArgs e) => Tick();

    /// <summary>One second of the motion clock: a sample of the job's pace, and every <see cref="CountEverySeconds"/>
    /// real seconds a count of the field. Public so tests can drive it without the timer.</summary>
    public void Tick()
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        lock (_tickGate)
        {
            if (!_open || _stopped) return; // no field, or a tick on its way when the backend stopped
            // The motion clock runs ten times faster in the simulator's time-lapse. The work is that clock's time; a
            // gap (the host held up, a tablet asleep) is judged on the real clock, whatever the rate was meanwhile.
            long real = Clock.Current.GetTimestamp();
            double frequency = Clock.Current.Frequency;
            double now = real / frequency;
            SampleJobPace(MotionClock.FromReal(real) / frequency, now);
            double scale = MotionClock.Scale;
            if (scale != _timerScale && _timer != null)
            {
                _timerScale = scale;
                _timer.Interval = IntervalFor(scale);
            }
            // The first tick of a field, then every CountEverySeconds (a tick may come a little early).
            bool due = !(now - _lastCountAt < CountEverySeconds - 0.25);
            if (due) _lastCountAt = now;
            if (due || _countPending) StartCount();
        }
    }

    /// <summary>The pace's sample at <paramref name="seconds"/> on the motion clock and
    /// <paramref name="realSeconds"/> on the real one (left out: the same clock); the job keeps what it has. It also
    /// takes the speed times the width for the other threads. The host loop's; public for the tests, which drive it
    /// without a field open.</summary>
    public void SampleJobPace(double seconds, double realSeconds = double.NaN)
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        if (_stopped) return;
        var job = _jobs.ActiveJob;
        if (!ReferenceEquals(job, _paceJob))
        {
            // Another job in use, or none (no path does it under an open field today: a job goes with its field).
            // The pace starts again from what that job has kept, and this sample is its first: the work so far
            // was the other job's, which has it, and is not written over the new one's.
            _paceJob = job;
            SessionNextJob();
            _jobPace.Start(job);
        }
        _jobPace.Sample(seconds, _coverage.ActualAreaCovered, IsWorking(), realSeconds, _sections.IsAnySectionOn,
            _coverage.TotalWorkedArea);
        // What this sample added to the job's work time and its ground painted for the first time is what it adds to
        // the session (after a Start above the sample is the job's first and adds nothing: what a job kept is not
        // counted again).
        var session = _session.Plus(_jobPace.StepWorkSeconds, _jobPace.StepNewSqM, _jobPace.StepWorkedSqM);
        if (!ReferenceEquals(session, _session)) Volatile.Write(ref _session, session);
        PublishPace();
        if (job != null) _jobPace.CopyTo(job);
    }

    /// <summary>The job's pace starts again: what the session counted of the job so far is kept within the job's own
    /// strips and joins the earlier jobs' (<see cref="SessionWorkTotals.NextJob"/>). Host loop.</summary>
    private void SessionNextJob()
    {
        var session = _session.NextJob();
        if (!ReferenceEquals(session, _session)) Volatile.Write(ref _session, session);
    }

    /// <summary>The applied area was deleted (the left bar's Delete Applied Area; <c>RemoteServerWiring</c> says so
    /// right after the map is emptied): the job starts again, its work time, its ground painted and its time with a
    /// section on from nothing, on the card at once and in the job. <see cref="JobPace"/> also sees the painted area
    /// fall to nothing between two samples, but a job with nothing painted yet (driven with the sections off, or a
    /// section on with the implement not yet over ground to paint) shows no fall, and its time with a section on
    /// stayed and was saved again (Sourcery on fork #568). The field and the selection have nothing painted from then
    /// on, on the card at once, and a count that was running with the ground as it was is dropped and made again: the
    /// card showed the ground deleted until a count after it ended, one more when a count was running (Sourcery on
    /// fork #326). Nothing with no field open.</summary>
    public void AppliedAreaDeleted()
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        lock (_tickGate)
        {
            if (!_open || _stopped) return;
            _paceJob = _jobs.ActiveJob;
            SessionNextJob();
            _jobPace.Start(0, 0);
            PublishPace();
            if (_paceJob != null) _jobPace.CopyTo(_paceJob);
            lock (_publishGate)
            {
                _generation++;
                if (double.IsFinite(_fieldPaintedSqM)) Volatile.Write(ref _fieldPaintedSqM, 0);
                if (double.IsFinite(_selectionPaintedSqM)) Volatile.Write(ref _selectionPaintedSqM, 0);
            }
            StartCount();
        }
    }

    /// <summary>Moving, and on the field or near it (anywhere, with no boundary).</summary>
    private bool IsWorking()
    {
        if (Math.Abs(_vehicle.Speed) < JobPace.MovingMps) return false;
        var outer = _field.CurrentBoundary?.OuterBoundary;
        if (outer == null || !outer.IsValid) return true;
        double e = _vehicle.Easting, n = _vehicle.Northing;
        return outer.IsPointInside(e, n) || DistanceToRing(outer.Points, e, n) <= PaceFieldReachM;
    }

    private static double DistanceToRing(IReadOnlyList<BoundaryPoint> pts, double e, double n)
    {
        double best = double.PositiveInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            double dx = b.Easting - a.Easting, dy = b.Northing - a.Northing, len2 = dx * dx + dy * dy;
            double t = len2 > 0 ? Math.Clamp(((e - a.Easting) * dx + (n - a.Northing) * dy) / len2, 0, 1) : 0;
            double px = a.Easting + t * dx - e, py = a.Northing + t * dy - n;
            best = Math.Min(best, px * px + py * py);
        }
        return Math.Sqrt(best);
    }

    /// <summary>The field's rings as the count takes them: the outer boundary and every obstacle (each a hole:
    /// nothing is applied in one, drive-through or not); null with no boundary.</summary>
    private IReadOnlyList<IReadOnlyList<Vec2>>? FieldRings()
    {
        var b = _field.CurrentBoundary;
        if (b?.OuterBoundary == null || !b.OuterBoundary.IsValid) return null;
        var rings = new List<IReadOnlyList<Vec2>> { RingOf(b.OuterBoundary.Points) };
        foreach (var inner in b.InnerBoundaries)
            if (inner.IsValid) rings.Add(RingOf(inner.Points));
        return rings;
    }

    private static Vec2[] RingOf(List<BoundaryPoint> pts)
    {
        var ring = new Vec2[pts.Count];
        for (int i = 0; i < ring.Length; i++) ring[i] = new Vec2(pts[i].Easting, pts[i].Northing);
        return ring;
    }

    /// <summary>Count the field and the selection on a worker thread (one count at a time; asked for while one runs,
    /// the next tick starts it); a result is dropped when the field closed or opened again meanwhile, and the
    /// selection's when it changed.</summary>
    private void StartCount()
    {
        var rings = FieldRings();
        Vec2[]? selection;
        int generation;
        lock (_publishGate)
        {
            if (rings == null)
            {
                Volatile.Write(ref _fieldInsideSqM, double.NaN);
                Volatile.Write(ref _fieldPaintedSqM, double.NaN);
            }
            selection = _selection;
            generation = _generation;
        }
        if (rings == null && selection == null) return;
        if (Interlocked.CompareExchange(ref _countInFlight, 1, 0) != 0) { _countPending = true; return; }
        _countPending = false;
        _ = Task.Run(() =>
        {
            try { Count(rings, selection, generation); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Field] Counting the ground left to paint failed");
            }
            finally
            {
                Interlocked.Exchange(ref _countInFlight, 0);
            }
        });
    }

    /// <summary>The count itself: the field (when it has a boundary), then the selection kept to it. Each result is
    /// written only if the field and the selection are still the ones counted, checked and written in one step with
    /// <see cref="Forget"/> and <see cref="SetAreaSelection"/>: checked first and written after, a count that ended
    /// as the field closed showed as the next field's.</summary>
    private void Count(IReadOnlyList<IReadOnlyList<Vec2>>? rings, Vec2[]? selection, int generation)
    {
        if (rings != null)
        {
            var (inside, painted) = _coverage.MeasureCoverage(rings);
            lock (_publishGate)
            {
                if (generation != _generation) return;
                Volatile.Write(ref _fieldInsideSqM, inside);
                Volatile.Write(ref _fieldPaintedSqM, painted);
            }
        }
        if (selection == null) return;
        var (selInside, selPainted) = _coverage.MeasureCoverage(new[] { selection }, rings);
        lock (_publishGate)
        {
            if (generation != _generation || !ReferenceEquals(selection, _selection)) return;
            Volatile.Write(ref _selectionInsideSqM, selInside);
            Volatile.Write(ref _selectionPaintedSqM, selPainted);
        }
    }

    /// <summary>Count the field and the selection now, on this thread: the host loop's, as it reads the boundary
    /// (tests).</summary>
    public void CountNow()
    {
        OwnerThread.Assert(_dispatcher, "Field progress");
        Vec2[]? selection;
        int generation;
        lock (_publishGate)
        {
            selection = _selection;
            generation = _generation;
        }
        Count(FieldRings(), selection, generation);
    }
}
