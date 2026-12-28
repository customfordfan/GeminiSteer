// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Track = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.ViewModels.SureTrack;

/// <summary>
/// SureTrack (a row-guidance system for planted rows): finite rows recorded by driving or from
/// the implement's working sections as it plants, row sets shown or hidden, and guidance across
/// them, either on the row nearest the tractor or on passes made across the row set
/// (<see cref="ISureTrackGuidanceService"/>). It drives the view model through its public members
/// only and holds every SureTrack state itself: a row is a curve recording finished with
/// <see cref="FinishRow"/> as the finish command's parameter, and AutoSteer going on is heard as
/// the view model's property change, the row under the tractor chosen before the GPS cycle is told.
/// <para><b>Thread.</b> Every member runs on the host loop (the web commands, the view model's
/// AutoSteer engage, its property changes). The GPS cycle's result arrives on the pipeline's worker
/// thread and is posted to the host loop before anything is read or changed.</para>
/// </summary>
public sealed class SureTrackController
{
    private readonly MainViewModel _vm;
    private readonly ConfigurationStore _store;
    private readonly IRowSelectionService _rows;
    private readonly ISureTrackRecorderService _recorder;
    private readonly ISureTrackGuidanceService _guidance;
    private readonly IGpsPipelineService _pipeline;
    private readonly IUiDispatcher _host;
    private readonly ILogger<SureTrackController>? _logger;
    private bool _started;
    private bool _recordingRow;
    private bool _picking;
    private bool _offerPending; // a field just opened with rows in it: asked once nothing else is shown

    public SureTrackController(
        MainViewModel vm,
        ConfigurationStore store,
        IRowSelectionService rows,
        ISureTrackRecorderService recorder,
        ISureTrackGuidanceService guidance,
        IGpsPipelineService pipeline,
        IUiDispatcher host,
        ILogger<SureTrackController>? logger = null)
    {
        _vm = vm;
        _store = store;
        _rows = rows;
        _recorder = recorder;
        _guidance = guidance;
        _pipeline = pipeline;
        _host = host;
        _logger = logger;
    }

    /// <summary>Whether a row set is being recorded from the implement's sections.</summary>
    public bool IsRecording => _recorder.IsRecording;

    /// <summary>The row set being recorded, or the last one that was.</summary>
    public string? RecordingRowSetId => _recorder.ActiveRowSetId;

    /// <summary>The operator stopped the recording (<see cref="StopRecording"/>): it does not start by itself again in
    /// this field (<see cref="SureTrackAutoRecord"/>). On the host loop.</summary>
    public event Action? StoppedByOperator;

    /// <summary>A field just opened with its saved rows not offered yet: nothing is recorded by itself before the answer.</summary>
    public bool IsOfferPending => _offerPending;

    /// <summary>The cross-width guidance (passes over a row set), for the screens.</summary>
    public ISureTrackGuidanceService Guidance => _guidance;

    /// <summary>The question when a field opens with saved rows: title, message, the button that uses them, the one
    /// that leaves them, and what using them does (the backend joins it to the view model's confirmation dialog).</summary>
    public event Action<string, string, string, string, Action>? Ask;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.FieldFullyLoaded += OnFieldLoaded;
        _vm.State.UI.PropertyChanged += OnUiChanged;
        _pipeline.CycleCompleted += OnCycle;
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _pipeline.CycleCompleted -= OnCycle;
        _vm.PropertyChanged -= OnViewModelChanged;
        _vm.FieldFullyLoaded -= OnFieldLoaded;
        _vm.State.UI.PropertyChanged -= OnUiChanged;
        _offerPending = false;
    }

    // ---- The offer when a field opens ------------------------------------------------------

    /// <summary>Whether <paramref name="tracks"/> hold recorded rows worth offering: a shown row with a line to steer.</summary>
    public static bool HasRowsToOffer(IEnumerable<Track> tracks) =>
        tracks.Any(t => t.IsRow && t.IsVisible && t.Points.Count >= 2);

    private void OnFieldLoaded(Models.Field? field)
    {
        if (field == null) return;
        _offerPending = true;
        Look();
    }

    private void OnUiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(Models.State.UIState.IsBusy) or nameof(Models.State.UIState.ActiveDialog))) return;
        if (!_host.CheckAccess()) { _host.Post(Look); return; }
        Look();
    }

    // "SureTrack Lines Available - Use Them?" once the field is open and nothing else is shown (the headland offer and
    // the other field questions go first); never over the map while AutoSteer steers. Yes turns the passes on with the
    // closest one chosen (no distance limit), No leaves them to the Tracks screen.
    private void Look()
    {
        if (!_started || !_offerPending) return;
        var ui = _vm.State.UI;
        if (ui.IsBusy || ui.IsDialogOpen) return;
        _offerPending = false;
        if (!_vm.IsFieldOpen || _guidance.IsEnabled || _recorder.IsRecording || _vm.IsAutoSteerEngaged) return;
        if (!HasRowsToOffer(_vm.SavedTracks)) return;
        _logger?.LogInformation("[SureTrack] Field opened with saved rows: offered");
        Ask?.Invoke("SureTrack Lines Available", "SureTrack Lines Available - Use Them?", "Use them", "Not now",
            () => EnableGuidance(null));
    }

    // ---- Rows ------------------------------------------------------------------------------

    /// <summary>A row recorded by driving: a curve recording whose points make a finite row.</summary>
    public void StartRowRecording()
    {
        _vm.StartCurveRecordingCommand?.Execute(null);
        _recordingRow = _vm.IsRecordingCurve;
        if (_recordingRow) _vm.StatusMessage = "Row: drive along the row, then Finish";
    }

    /// <summary>Whether the curve being recorded is a row (its Finish makes a row, not a curve).</summary>
    public bool IsRecordingRow => _recordingRow && _vm.IsRecordingCurve;

    /// <summary>Finish the row being recorded: the view model ends the recording and hands its points here.</summary>
    public void FinishRowRecording()
    {
        _vm.FinishCurveRecordingCommand?.Execute((Action<List<Vec3>>)FinishRow);
        if (!_vm.IsRecordingCurve) _recordingRow = false;
    }

    private void FinishRow(List<Vec3> points)
    {
        _recordingRow = false;
        var rowPoints = Models.Guidance.CurveProcessing.CalculateHeadings(points);
        var row = Track.FromRow(NextRowName(), rowPoints);
        foreach (var t in _vm.SavedTracks) t.IsActive = false;
        _vm.AddSavedTrack(row);
        Invalidate();
        _vm.SelectedTrack = row;
        _vm.SaveTracksToFile();
        _vm.StatusMessage = $"Created row with {rowPoints.Count} points: {row.Name}";
        _logger?.LogDebug("[SureTrack] Row recorded: {Name}, {Count} points", row.Name, rowPoints.Count);
    }

    /// <summary>Choose the row (or, with cross-width guidance on, the pass) nearest the tractor.</summary>
    public void SelectNearestRow()
    {
        if (TryNearest(out var track, out var distance, out var what))
        {
            ChangeTrack(track, "SureTrack pass changed");
            _vm.StatusMessage = $"Selected {track.Name} ({distance:F2} m)";
        }
        else _vm.ReportFailure($"No {what} within capture distance");
    }

    public void StartRecording(string? rowSetName)
    {
        if (!_vm.IsFieldOpen) { _vm.ReportFailure("Open a field before recording SureTrack rows"); return; }
        if (_recorder.IsRecording)
        {
            _vm.StatusMessage = $"SureTrack recording already active ({_recorder.ActiveRowSetName})";
            return;
        }
        _recorder.Start(rowSetName);
        _vm.StatusMessage = $"SureTrack recording started: {_recorder.ActiveRowSetName}";
    }

    /// <summary>The operator's stop.</summary>
    public void StopRecording()
    {
        if (!_recorder.IsRecording) return;
        EndRecording();
        StoppedByOperator?.Invoke();
    }

    /// <summary>The recording ended and its rows kept, by whoever started it.</summary>
    public void EndRecording()
    {
        if (!_recorder.IsRecording) return;
        string setName = _recorder.ActiveRowSetName ?? "SureTrack";
        Commit(_recorder.Stop());
        _vm.StatusMessage = $"SureTrack stopped: {setName} ({_recorder.CompletedRowCount} rows)";
    }

    public void SetRowSetVisible(string rowSetId, bool visible)
    {
        if (string.IsNullOrWhiteSpace(rowSetId)) return;
        bool passesSteer = OwnsSteering;
        bool changed = false;
        foreach (var t in _vm.SavedTracks)
        {
            if (t.IsRow && string.Equals(t.RowMeta?.RowSetId, rowSetId, StringComparison.Ordinal))
            {
                t.IsVisible = visible;
                changed = true;
            }
        }
        if (!changed) return;
        Invalidate();
        _vm.OnTrackVisibilityChanged(); // a hidden row being steered stops guidance, and the tracks are saved
        PutOnRemadePasses(passesSteer, "SureTrack row set shown or hidden"); // the passes run over the rows shown
    }

    public void DeleteRowSet(string? rowSetId)
    {
        if (string.IsNullOrWhiteSpace(rowSetId)) return;
        var toRemove = _vm.SavedTracks
            .Where(t => t.IsRow && string.Equals(t.RowMeta?.RowSetId, rowSetId, StringComparison.Ordinal))
            .ToList();
        if (toRemove.Count == 0) return;

        bool steeredOnIt = _vm.SelectedTrack != null
            && (toRemove.Contains(_vm.SelectedTrack)
                || (_guidance.IsEnabled && _guidance.OwnsTrack(_vm.SelectedTrack)
                    && string.Equals(_guidance.ActiveRowSetId, rowSetId, StringComparison.Ordinal)));
        bool passesSteer = !steeredOnIt && OwnsSteering;
        if (steeredOnIt) ChangeTrack(null, "SureTrack row set deleted");
        if (_guidance.IsEnabled && string.Equals(_guidance.ActiveRowSetId, rowSetId, StringComparison.Ordinal))
            _guidance.Disable();

        foreach (var t in toRemove) _vm.SavedTracks.Remove(t);
        Invalidate();
        // guiding over several sets: a pass over the rows deleted is let go, the others' stay as they were
        PutOnRemadePasses(passesSteer, "SureTrack row set deleted");
        _vm.SaveTracksToFile();
        _vm.StatusMessage = $"Deleted {toRemove.Count} SureTrack rows";
    }

    // ---- Cross-width guidance --------------------------------------------------------------

    public void EnableGuidance(string? rowSetId)
    {
        if (!_vm.IsFieldOpen) { _vm.ReportFailure("Open a field first"); return; }
        var snap = _guidance.Enable(_vm.SavedTracks, rowSetId);
        if (!snap.IsEnabled || snap.Passes.Count == 0)
        {
            _vm.ReportFailure("No planted rows available to build SureTrack passes");
            return;
        }
        _vm.IsAutoTrackEnabled = false; // Auto Track picks among the saved tracks, which the passes are not
        var v = _vm.State.Vehicle;
        var near = _guidance.FindNearestPass(_vm.SavedTracks, new Vec2(v.Easting, v.Northing),
            v.Heading * Math.PI / 180.0, maxCaptureDistanceMeters: 1000.0, maxHeadingDiffDegrees: 89.0);
        ChangeTrack(near?.Track ?? snap.Passes[0].Track, "SureTrack enabled");
        _vm.StatusMessage = $"SureTrack ready: {snap.Passes.Count} pass(es) ({snap.GuidanceRowCount} rows)";
    }

    public void DisableGuidance()
    {
        if (!_guidance.IsEnabled) return;
        bool owned = _guidance.OwnsTrack(_vm.SelectedTrack);
        if (owned) ChangeTrack(null, "SureTrack disabled");
        _guidance.Disable();
        _vm.StatusMessage = "SureTrack cross-width guidance off";
    }

    /// <summary>Whether the cross-width passes steer now: on, with one of them chosen or none.</summary>
    public bool OwnsSteering => _guidance.IsEnabled && (_vm.SelectedTrack == null || _guidance.OwnsTrack(_vm.SelectedTrack));

    /// <summary>
    /// A lateral move or the line cycle button while the passes steer: the next pass that way.
    /// <paramref name="right"/> is the driver's right (the pass order runs along the row set, so
    /// driving it the other way round the sides change).
    /// </summary>
    public void StepSide(bool right)
    {
        int delta = right ? 1 : -1;
        if (_vm.SelectedTrack != null && !_vm.State.Guidance.IsHeadingSameWay) delta = -delta;
        StepPass(delta);
    }

    public void StepPass(int delta)
    {
        if (!_guidance.IsEnabled) return;
        var next = _guidance.StepPass(_vm.SavedTracks, _vm.SelectedTrack, delta);
        if (next == null) { _vm.ReportFailure("No SureTrack passes available"); return; }
        if (ReferenceEquals(next.Track, _vm.SelectedTrack)) return;
        ChangeTrack(next.Track, "SureTrack pass changed");
        _vm.StatusMessage = $"Active pass: {next.Track.Name}";
    }

    /// <summary>An SureTrack setting or the tool changed: the passes are made again, and the tractor put on the nearest.</summary>
    public void RefreshAfterConfigChange() => PutOnRemadePasses(OwnsSteering, "SureTrack layout updated");

    /// <summary>The passes made again after a change of their rows or settings. With them steering before it
    /// (<paramref name="steered"/>, asked before the change: the web server's thread may make them again first) and the
    /// pass chosen no longer one of them, the nearest is chosen, AutoSteer off first (<see cref="ChangeTrack"/>); with
    /// none left, none is.</summary>
    private void PutOnRemadePasses(bool steered, string why)
    {
        if (!_guidance.IsEnabled) return;
        var snap = _guidance.Refresh(_vm.SavedTracks);
        if (!steered) return;
        if (!snap.IsEnabled || snap.Passes.Count == 0) { ChangeTrack(null, why); return; }
        if (_guidance.OwnsTrack(_vm.SelectedTrack)) return;
        var v = _vm.State.Vehicle;
        var near = _guidance.FindNearestPass(_vm.SavedTracks, new Vec2(v.Easting, v.Northing),
            v.Heading * Math.PI / 180.0, maxCaptureDistanceMeters: 1000.0, maxHeadingDiffDegrees: 89.0);
        ChangeTrack(near?.Track ?? snap.Passes[0].Track, why);
    }

    // ---- Hooks -----------------------------------------------------------------------------

    /// <summary>
    /// Before AutoSteer goes on, with *Select the nearest row* on: the row (or pass) under the
    /// tractor is chosen, and with none within the capture distance AutoSteer does not go on.
    /// </summary>
    /// <summary>The screen's AutoSteer button, before the view model checks there is a line: with rows and
    /// none chosen yet, the row under the tractor is chosen, or false once the operator is told why not.</summary>
    public bool PrepareEngage() => BeforeEngage();

    private bool BeforeEngage()
    {
        if (_vm.IsContourModeOn || !_store.Guidance.IsAutoSelectRowEnabled) return true;
        var selected = _vm.SelectedTrack;
        bool rowsSteer = OwnsSteering
            || (selected?.IsRow == true)
            || (selected == null && _vm.SavedTracks.Any(t => t.IsRow && t.IsVisible && t.Points.Count >= 2));
        if (!rowsSteer) return true;
        if (!TryNearest(out var track, out _, out var what))
        {
            _vm.ReportFailure($"AutoSteer not available - no {what} within capture distance");
            return false;
        }
        if (!ReferenceEquals(selected, track)) _vm.SelectedTrack = track;
        return true;
    }

    private void OnCycle(Models.State.GpsCycleResult result) => _host.Post(AfterCycle);

    private void AfterCycle()
    {
        if (!_started) return;
        if (_recorder.IsRecording) Commit(_recorder.Sample());

        // With the passes steering and AutoSteer off, the chosen pass follows the tractor (the
        // nearest within the capture distance, or the implement's width if that is wider).
        if (!_guidance.IsEnabled || _vm.IsAutoSteerEngaged || !_guidance.OwnsTrack(_vm.SelectedTrack)
            || !_store.Guidance.IsAutoSelectRowEnabled) return;
        if (_vm.IsAutoTrackEnabled) _vm.IsAutoTrackEnabled = false;
        var v = _vm.State.Vehicle;
        var found = _guidance.FindNearestPass(_vm.SavedTracks, new Vec2(v.Easting, v.Northing),
            v.Heading * Math.PI / 180.0,
            Math.Max(_store.Guidance.RowCaptureDistance, _store.ActualToolWidth),
            _store.Guidance.RowCaptureHeadingDegrees);
        if (found is { } f && !ReferenceEquals(f.Track, _vm.SelectedTrack)) _vm.SelectedTrack = f.Track;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsRecordingCurve) && !_vm.IsRecordingCurve) _recordingRow = false;
        if (e.PropertyName == nameof(MainViewModel.IsAutoSteerEngaged) && _vm.IsAutoSteerEngaged && !_picking)
        {
            // AutoSteer just went on (any door: a screen, the steer switch, a hotkey): the row under the tractor
            // is chosen now, before the view model tells the GPS cycle, or AutoSteer goes off again with why.
            _picking = true;
            try { if (!BeforeEngage()) _vm.ToggleAutoSteerCommand?.Execute("SureTrack: no row within capture distance"); }
            finally { _picking = false; }
            return;
        }
        if (e.PropertyName != nameof(MainViewModel.IsFieldOpen) || _vm.IsFieldOpen) return;
        // The field closed: its rows went with it.
        if (_recorder.IsRecording) _logger?.LogInformation("[SureTrack] Field closed while recording a row set: recording dropped");
        _recorder.Reset();
        _guidance.Reset();
        _rows.Invalidate();
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private bool TryNearest(out Track track, out double distance, out string what)
    {
        var v = _vm.State.Vehicle;
        var pivot = new Vec2(v.Easting, v.Northing);
        double heading = v.Heading * Math.PI / 180.0;
        var match = _guidance.IsEnabled
            ? _guidance.FindNearestPass(_vm.SavedTracks, pivot, heading,
                _store.Guidance.RowCaptureDistance, _store.Guidance.RowCaptureHeadingDegrees)
            : _rows.FindNearestRow(_vm.SavedTracks, pivot, heading,
                _store.Guidance.RowCaptureDistance, _store.Guidance.RowCaptureHeadingDegrees);
        what = _guidance.IsEnabled ? "SureTrack pass" : "row";
        track = match?.Track!;
        distance = match?.DistanceMeters ?? double.NaN;
        return match != null;
    }

    /// <summary>Another track chosen by SureTrack: AutoSteer goes off first, so the tractor never swings onto it by itself.</summary>
    private void ChangeTrack(Track? track, string why)
    {
        if (ReferenceEquals(track, _vm.SelectedTrack)) return;
        if (_vm.IsAutoSteerEngaged) _vm.ToggleAutoSteerCommand?.Execute(why);
        _vm.SelectedTrack = track;
    }

    private void Commit(IReadOnlyList<Track> rows)
    {
        if (rows.Count == 0) return;
        for (int i = 0; i < rows.Count; i++) _vm.AddSavedTrack(rows[i]);
        Invalidate();
        _vm.SaveTracksToFile();
    }

    private void Invalidate()
    {
        _rows.Invalidate();
        _guidance.Invalidate();
    }

    private string NextRowName()
    {
        int n = 1;
        while (_vm.SavedTracks.Any(t => string.Equals(t.Name, Name(n), StringComparison.OrdinalIgnoreCase))) n++;
        return Name(n);
        static string Name(int i) => string.Create(CultureInfo.InvariantCulture, $"Row {i}");
    }
}
