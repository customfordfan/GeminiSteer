// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.ViewModels.SureTrack;

/// <summary>
/// SureTrack on by default with a trusted implement receiver: with a field open and the implement's own GPS followed
/// (<c>ImplementGpsService.IsReceiverTrusted</c>: both receivers RTK fixed at the same instant, the rule the sections and
/// the painted area go by, or the simulator's own implement) for <see cref="TrustedSeconds"/>, the rows are recorded without anybody pressing Record. It only
/// records: it chooses no line and never touches AutoSteer.
/// <list type="bullet">
/// <item>Not while the operator is asked something (the field's saved lines are offered first) or a field is still
/// opening, nor while the passes over recorded rows guide: that is driving rows again, not making them. A recording it
/// started ends then; one the operator started goes on.</item>
/// <item>Stopped by the operator it stays stopped until the field is closed and opened again.</item>
/// <item>The receiver lost, the recording goes on by the model's place, as the painted area does: a pass has no gap for
/// a moment without RTK.</item>
/// <item>The implement's rows changed under a recording it started (sections, rows a section, spacing, offsets): that
/// row set is finished and another begun, as a set's rows are all of one implement.</item>
/// </list>
/// The operator is told once for each field opened.
/// <para><b>Thread.</b> The host loop owns all of its state: its own 1 s timer (<see cref="Tick"/>), and the
/// operator's stop, raised by <see cref="SureTrackController"/> on the host loop.</para>
/// </summary>
public sealed class SureTrackAutoRecord
{
    /// <summary>How long the implement's receiver must have been followed before a recording is started.</summary>
    public const int TrustedSeconds = 3;

    private readonly SureTrackController _sureTrack;
    private readonly FieldState _field;
    private readonly UIState _ui;
    private readonly ConfigurationStore _store;
    private readonly IUiDispatcher _host;
    private readonly Func<bool> _receiverTrusted;
    private readonly ILogger<SureTrackAutoRecord>? _logger;
    private readonly IUiTimer _timer;

    private Models.Field? _openField;
    private int _trustedFor;        // ticks in a row
    private bool _stoppedByHand;    // in the field open now
    private bool _told;             // in the field open now
    private string? _startedSetId;  // the row set of the recording this started, null with none
    private (int Rows, int PerSection, double Spacing, double Right, double Ahead) _startedRows;

    /// <param name="receiverTrusted">Whether the implement's own receiver is followed now.</param>
    public SureTrackAutoRecord(SureTrackController sureTrack, FieldState field, UIState ui, ConfigurationStore store,
        IUiDispatcher host, IUiTimerFactory timers, Func<bool> receiverTrusted, ILogger<SureTrackAutoRecord>? logger = null)
    {
        _sureTrack = sureTrack;
        _field = field;
        _ui = ui;
        _store = store;
        _host = host;
        _receiverTrusted = receiverTrusted;
        _logger = logger;
        _timer = timers.Create();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>What the operator is told, as a toast (the backend joins it to the view model's).</summary>
    public event Action<string>? Notice;

    public void Start()
    {
        _sureTrack.StoppedByOperator -= OnStoppedByOperator;
        _sureTrack.StoppedByOperator += OnStoppedByOperator;
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _sureTrack.StoppedByOperator -= OnStoppedByOperator;
        ForgetField(null);
    }

    private void OnStoppedByOperator()
    {
        _stoppedByHand = true;
        _startedSetId = null;
    }

    private void ForgetField(Models.Field? now)
    {
        _openField = now;
        _trustedFor = 0;
        _stoppedByHand = false;
        _told = false;
        _startedSetId = null;
    }

    /// <summary>One look, on the host loop, each second. The tests drive it.</summary>
    public void Tick()
    {
        OwnerThread.Assert(_host, "SureTrack's recording by itself");
        var field = _field.ActiveField;
        if (!ReferenceEquals(field, _openField)) ForgetField(field);
        if (field == null) return;

        _trustedFor = _receiverTrusted() ? Math.Min(_trustedFor + 1, TrustedSeconds) : 0;

        if (_sureTrack.IsRecording)
        {
            if (_startedSetId == null || _sureTrack.RecordingRowSetId != _startedSetId) return; // the operator's own
            if (_sureTrack.Guidance.IsEnabled) End("the recorded rows guide now");
            else if (RowsNow() != _startedRows) End("the implement's rows changed"); // another set from the next look on
            return;
        }

        _startedSetId = null;
        if (_stoppedByHand || _trustedFor < TrustedSeconds || _sureTrack.Guidance.IsEnabled
            || _ui.IsBusy || _ui.IsDialogOpen || _sureTrack.IsOfferPending) return;

        var rows = RowsNow();
        _sureTrack.StartRecording(null);
        if (!_sureTrack.IsRecording) return;
        _startedSetId = _sureTrack.RecordingRowSetId;
        _startedRows = rows;
        _logger?.LogInformation("[SureTrack] Recording started by itself, the implement's receiver followed: {Rows} rows, set {Set}",
            rows.Rows, _startedSetId);
        if (_told) return;
        _told = true;
        Notice?.Invoke("SureTrack is recording your rows. To stop it: Tracks, Stop SureTrack.");
    }

    private void End(string why)
    {
        _sureTrack.EndRecording();
        _startedSetId = null;
        _logger?.LogInformation("[SureTrack] Recording started by itself ended: {Why}", why);
    }

    private (int Rows, int PerSection, double Spacing, double Right, double Ahead) RowsNow() =>
        (ImplementRows.Count(_store), _store.Tool.RowsPerSection, Math.Round(ImplementRows.Spacing(_store), 6),
            _store.Tool.SureTrackRowLateralOffset, _store.Tool.SureTrackRowLongitudinalOffset);
}
