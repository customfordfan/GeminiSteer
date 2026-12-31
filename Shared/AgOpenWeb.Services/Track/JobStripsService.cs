// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Job;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Track;

/// <summary>A job of the open field that has strips, so SureTrack lines can be made from it.</summary>
public sealed record StripJob(string TaskName, string WorkType, DateTime LastOpenedAt);

/// <summary>
/// Keeps where every row of the implement ran, by job, all the time and without asking (<c>strips.geojsonl</c> in the
/// job's folder, <see cref="GeoJsonFieldService.AppendJobStrips"/>), so SureTrack lines can be made later from any job
/// (<see cref="LoadRowsAsync"/>). The rows are the recorder's (<see cref="ISureTrackRecorderService"/>), from the
/// implement's real place.
/// <list type="bullet">
/// <item>Worked with no job, the strips wait in memory; they go into the job the operator makes for the work when the
/// field closes, and with none made they are dropped, as the painted area is.</item>
/// <item>The implement's rows set otherwise start a new run: strips of another implement.</item>
/// <item>Once RTK has been seen, rows are followed only while it is fixed: float is decimetres off and plain GPS a
/// metre, and a line made from it would be driven as if it were right.</item>
/// <item>While SureTrack steers by this same job's strips (<see cref="GuidingBy"/>) nothing is kept: the same rows a
/// second time, a few centimetres off, would be a pass on top of a pass.</item>
/// </list>
/// <para><b>Thread.</b> The host loop owns all of it: the GPS cycle's end is posted there, and the job service raises its
/// change there. The file is read and written by one task after another off it (<see cref="_disk"/>), so what was
/// handed over is on the disk before it is read, and the host loop never waits. <see cref="Jobs"/> is one list
/// replaced whole, for the web server's threads. Debug and test builds fail a call from another thread.</para>
/// </summary>
public sealed class JobStripsService
{
    private const int RtkFixed = 4;

    private readonly ISureTrackRecorderService _recorder;
    private readonly IJobService _jobs;
    private readonly IGpsPipelineService _pipeline;
    private readonly ConfigurationStore _store;
    private readonly FieldState _field;
    private readonly VehicleState _vehicle;
    private readonly IUiDispatcher _host;
    private readonly ILogger<JobStripsService>? _logger;
    private readonly Action _afterCycle;

    private bool _started;
    private Models.Field? _openField;
    private string? _job;                               // the job the strips go to
    private readonly List<JobStrip> _waiting = new();   // worked with no job
    private (int Rows, int PerSection, double Spacing, double Right, double Ahead) _rows;
    private bool _rtkSeen;
    private Task _disk = Task.CompletedTask;
    private IReadOnlyList<StripJob> _withStrips = Array.Empty<StripJob>();
    private int _posted; // a look is already on its way to the host loop

    public JobStripsService(ISureTrackRecorderService recorder, IJobService jobs, IGpsPipelineService pipeline,
        ConfigurationStore store, FieldState field, VehicleState vehicle, IUiDispatcher host,
        ILogger<JobStripsService>? logger = null)
    {
        _recorder = recorder;
        _jobs = jobs;
        _pipeline = pipeline;
        _store = store;
        _field = field;
        _vehicle = vehicle;
        _host = host;
        _logger = logger;
        _afterCycle = () => { Volatile.Write(ref _posted, 0); AfterCycle(); };
    }

    /// <summary>The open field's jobs with strips, the last worked first. Any thread.</summary>
    public IReadOnlyList<StripJob> Jobs => Volatile.Read(ref _withStrips);

    /// <summary>The job whose strips SureTrack steers by now, null for none. Host loop.</summary>
    public string? GuidingBy { get; set; }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _jobs.ActiveJobChanged += OnJobChanged;
        _pipeline.CycleCompleted += OnCycle;
    }

    /// <summary>Ends the rows under way and waits a moment for the disk.</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _pipeline.CycleCompleted -= OnCycle;
        _jobs.ActiveJobChanged -= OnJobChanged;
        EndRun();
        if (!_disk.Wait(TimeSpan.FromSeconds(2))) _logger?.LogWarning("[Strips] The disk was still busy at the stop");
    }

    private void OnCycle(GpsCycleResult result)
    {
        if (Interlocked.Exchange(ref _posted, 1) == 0) _host.Post(_afterCycle);
    }

    private void AfterCycle()
    {
        if (_started) Sample();
    }

    /// <summary>One look at the implement, on the host loop after each GPS cycle. The tests drive it.</summary>
    public void Sample()
    {
        OwnerThread.Assert(_host, "The job's strips");
        FollowField();
        if (_openField == null) return;

        if (GuidingBy != null && GuidingBy == _job)
        {
            EndRun();
            return;
        }
        var rows = RowsNow();
        if (_recorder.IsRecording && rows != _rows) EndRun();
        if (!_recorder.IsRecording)
        {
            _rows = rows;
            _recorder.Start();
        }
        int fix = _vehicle.FixQuality;
        if (fix == RtkFixed) _rtkSeen = true;
        Keep(_recorder.Sample(!_rtkSeen || fix == RtkFixed));
    }

    /// <summary>The job's applied area deleted: its strips go with it, as AgOpenGPS deletes contours and sections together.</summary>
    public void AppliedAreaDeleted()
    {
        OwnerThread.Assert(_host, "The job's strips");
        _recorder.Reset();
        _waiting.Clear();
        if (_openField?.DirectoryPath is not { } dir || _job is not { } job) return;
        OnDisk("delete", () => GeoJsonFieldService.DeleteJobStrips(dir, job));
        ListJobs();
    }

    /// <summary>A job's strips as rows to guide by, everything finished so far in them.</summary>
    public Task<List<TrackModel>> LoadRowsAsync(string taskName)
    {
        OwnerThread.Assert(_host, "The job's strips");
        if (_field.ActiveField?.DirectoryPath is not { Length: > 0 } dir) return Task.FromResult(new List<TrackModel>());
        if (taskName == _job && _recorder.IsRecording) EndRun(); // the pass under way as far as it got
        var rows = new List<TrackModel>();
        var read = OnDisk("read", () => rows = GeoJsonFieldService.LoadJobRows(dir, taskName));
        return read.ContinueWith(_ => rows, TaskScheduler.Default);
    }

    private void FollowField()
    {
        var field = _field.ActiveField is { DirectoryPath.Length: > 0 } open ? open : null;
        if (ReferenceEquals(field, _openField)) return;
        _recorder.Reset(); // what belonged to a job went to it as the job was let go, before the field was
        _waiting.Clear();
        _openField = field;
        _rtkSeen = false;
        GuidingBy = null;
        _job = field != null ? JobOf(field, _jobs.ActiveJob) : null;
        ListJobs();
    }

    private static string? JobOf(Models.Field field, Job? job) =>
        job != null && string.Equals(job.FieldName, field.Name, StringComparison.OrdinalIgnoreCase) ? job.TaskName : null;

    // Another job, or none as the field closes: what was worked until now is the last one's.
    private void OnJobChanged(object? sender, Job? job)
    {
        if (!_host.CheckAccess()) { _host.Post(() => OnJobChanged(sender, job)); return; }
        FollowField();
        if (_openField == null) return;
        EndRun();
        _job = JobOf(_openField, job);
        if (_job == null || _waiting.Count == 0) { ListJobs(); return; }
        var worked = _waiting.ToArray(); // the work done with no job is this one's now
        _waiting.Clear();
        Write(worked);
    }

    private void EndRun()
    {
        if (_recorder.IsRecording) Keep(_recorder.Stop());
    }

    private void Keep(IReadOnlyList<TrackModel> finished)
    {
        if (finished.Count == 0) return;
        var strips = finished.Where(t => t.RowMeta != null).Select(t => new JobStrip(
            t.RowMeta!.RowSetId, t.RowMeta.SourcePassIndex, t.RowMeta.RowIndexInPass, t.RowMeta.RowsInPass,
            t.RowMeta.RowSpacingMeters, _rows.PerSection, _rows.Right, _rows.Ahead, t.Points)).ToArray();
        if (_job == null) _waiting.AddRange(strips);
        else Write(strips);
    }

    private void Write(JobStrip[] strips)
    {
        string dir = _openField!.DirectoryPath, job = _job!;
        OnDisk("write", () => GeoJsonFieldService.AppendJobStrips(dir, job, strips));
        if (!Jobs.Any(j => j.TaskName == job)) ListJobs();
    }

    /// <summary>Looks for the field's jobs with strips again (one deleted, one copied in).</summary>
    public void RefreshJobs()
    {
        OwnerThread.Assert(_host, "The job's strips");
        ListJobs();
    }

    private void ListJobs()
    {
        if (_openField is not { } field)
        {
            Volatile.Write(ref _withStrips, Array.Empty<StripJob>());
            return;
        }
        OnDisk("list", () =>
        {
            var found = _jobs.ListJobs(field.Name)
                .Where(j => GeoJsonFieldService.HasJobStrips(field.DirectoryPath, j.TaskName))
                .OrderByDescending(j => j.LastOpenedAt)
                .Select(j => new StripJob(j.TaskName, j.WorkType, j.LastOpenedAt)).ToArray();
            _host.Post(() => { if (ReferenceEquals(field, _openField)) Volatile.Write(ref _withStrips, found); });
        });
    }

    // One after another, in the order asked. A disk that refuses is logged: the work goes on.
    private Task OnDisk(string what, Action action) =>
        _disk = _disk.ContinueWith(_ =>
        {
            try { action(); }
            catch (Exception ex) { _logger?.LogError(ex, "[Strips] Could not {What} the job's strips", what); }
        }, TaskScheduler.Default);

    private (int, int, double, double, double) RowsNow() =>
        (ImplementRows.Count(_store), _store.Tool.RowsPerSection, Math.Round(ImplementRows.Spacing(_store), 6),
            _store.Tool.SureTrackRowLateralOffset, _store.Tool.SureTrackRowLongitudinalOffset);
}
