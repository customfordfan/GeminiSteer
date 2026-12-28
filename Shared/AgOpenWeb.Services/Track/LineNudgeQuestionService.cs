// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// A line chosen whose nudge may be one nobody made is asked about (fork only). A line keeps the pass it was left on and
/// its nudge as one number, the pass times the pass width plus the nudge, and the width beside it
/// (<see cref="TrackPassPosition"/>); a line saved before the width was kept (3 Dec 2026) is given one as the field
/// loads, when its number is whole passes of the implement in use or of a tool profile in the data folder
/// (<see cref="TrackPassPosition.CountedWidth"/>). When none fits, the number is read in the width in use and what is
/// left over is shown as a nudge, which the next save keeps as the operator's own. A tester copied his fields from the
/// tablet that had the sprayer's profile to one with only the seed drill's: a line left 2 passes of the 8 m boom out
/// (-16 m) opened with the 2.956 m drill 1.22 m off its passes, told only by a toast, and the close saved it so
/// (Monte, 7 Dec 2026). Such a line, chosen with a nudge that shows (1 cm or more) and no width kept, is now asked about
/// once: as it is asked the line is given the width in use beside its number, as a save would (its pass and nudge read
/// the same), <i>Remove the nudge</i> does what the AB line options' reset does (the backend joins
/// <see cref="ResetNudge"/> to the view model's command), and <i>Keep it</i> (or a tap beside the dialog) leaves it, kept
/// as the operator's: it is not asked again, whichever line is chosen before the next save. Nothing is asked or changed
/// while AutoSteer is on: the line never moves under the tractor and no dialog covers the map while it steers. A toast
/// says the line will be asked about, and it is once AutoSteer is off (a cycle that says so; Sourcery on fork #649: the
/// line was marked asked and never was). A safety fix: no Fork Extras switch.
///
/// <para><b>Thread.</b> The host loop owns its state (the line waiting to be asked about, the lines asked about in this
/// field): the view model writes the field state's active track and the UI state's busy flag and dialog there, and the
/// question's answer comes back there from the view model's dialog, and the line's width is written there, as the view
/// model's save writes it. A change raised off the host loop is posted to it. The pipeline's cycle (its worker thread)
/// only reads a flag and posts one look once AutoSteer is off, while a line waits for it.
/// <see cref="Ask"/>, <see cref="ResetNudge"/> and <see cref="Notice"/> are raised there. The question waits while a
/// field is opening (busy) or another dialog is open, so it never takes the place of one: the view model has one dialog
/// at a time. <see cref="IGpsPipelineService.IsAutoSteerEngaged"/> is read from there, as the Fork Extras service reads
/// it. Debug and test builds fail a call from another thread where one is checked.</para>
/// </summary>
public sealed class LineNudgeQuestionService
{
    /// <summary>A nudge under this (m) is not shown by the pass label (it rounds to 0 cm): nothing to ask.</summary>
    public const double ShownNudgeM = 0.005;

    private readonly FieldState _field;
    private readonly UIState _ui;
    private readonly ConfigurationStore _store;
    private readonly IGpsPipelineService _pipeline;
    private readonly IUiDispatcher _host;
    private readonly ILogger<LineNudgeQuestionService> _logger;

    private Models.Track.Track? _waiting; // chosen with a nudge nobody may have made: asked once nothing else is shown
    private Models.Track.Track? _toldHeld; // the line the operator was told waits for AutoSteer off (told once)
    private int _heldByAutoSteer;         // 1 while a line waits for AutoSteer off; the cycle's thread reads it
    private bool _started;

    public LineNudgeQuestionService(FieldState field, UIState ui, ConfigurationStore store, IGpsPipelineService pipeline,
        IUiDispatcher host, ILogger<LineNudgeQuestionService> logger)
    {
        _field = field;
        _ui = ui;
        _store = store;
        _pipeline = pipeline;
        _host = host;
        _logger = logger;
    }

    /// <summary>The question: title, message, the button that removes the nudge, the one that keeps it, and what
    /// removing does (the backend joins it to the view model's confirmation dialog).</summary>
    public event Action<string, string, string, string, Action>? Ask;

    /// <summary>Reset the active line's nudge, as the AB line options' reset does: raised with no parameter, as a
    /// command is run, so the backend joins the view model's command's <c>Execute</c> to it (and lets go of it
    /// again).</summary>
    public event Action<object?>? ResetNudge;

    /// <summary>What the operator is told, as a toast (the backend joins it to the view model's).</summary>
    public event Action<string>? Notice;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _field.PropertyChanged += OnFieldChanged;
        _ui.PropertyChanged += OnUiChanged;
        _pipeline.CycleCompleted += OnCycle;
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _field.PropertyChanged -= OnFieldChanged;
        _ui.PropertyChanged -= OnUiChanged;
        _pipeline.CycleCompleted -= OnCycle;
        _waiting = null;
        _toldHeld = null;
        Interlocked.Exchange(ref _heldByAutoSteer, 0);
    }

    /// <summary>
    /// The nudge a line chosen with <paramref name="widthMinusOverlap"/> in use reads as when nobody may have made it:
    /// no width kept beside its number (<see cref="TrackPassPosition.IsKeptWidth"/>) and what is left over after whole
    /// passes of the width in use shown by the pass label. Null otherwise (a width kept: the nudge is the one kept; no
    /// implement set up; nothing left over). Pure.
    /// </summary>
    public static double? NudgeNobodyMayHaveMade(Models.Track.Track track, double widthMinusOverlap)
    {
        if (TrackPassPosition.IsKeptWidth(track.PassWidth) || !TrackPassPosition.IsKeptWidth(widthMinusOverlap)) return null;
        var (_, nudge) = TrackPassPosition.Read(track, widthMinusOverlap);
        return Math.Abs(nudge) >= ShownNudgeM ? nudge : null;
    }

    private double WidthInUse => _store.ActualToolWidth - _store.Tool.Overlap;

    private void OnFieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(FieldState.ActiveTrack) or nameof(FieldState.ActiveField))) return;
        if (!_host.CheckAccess()) { _host.Post(() => FieldChanged(e.PropertyName)); return; }
        FieldChanged(e.PropertyName);
    }

    private void FieldChanged(string? property)
    {
        OwnerThread.Assert(_host, "The line whose nudge is asked about");
        if (!_started) return;
        if (property == nameof(FieldState.ActiveField))
        {
            _waiting = null; // another field (or none): its lines are new ones, each chosen as it opens
            _toldHeld = null;
            return;
        }
        var track = _field.ActiveTrack;
        _waiting = track != null && NudgeNobodyMayHaveMade(track, WidthInUse) != null ? track : null;
        if (_waiting != null) _host.Post(Look); // after the choice is made whole (the view model's setter pushes it on)
    }

    // The pipeline's worker thread, every fix: nothing but a flag read while no line waits for AutoSteer off.
    private void OnCycle(GpsCycleResult result)
    {
        if (!result.IsAutoSteerEngaged && Interlocked.Exchange(ref _heldByAutoSteer, 0) == 1) _host.Post(Look);
    }

    private void OnUiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(UIState.IsBusy) or nameof(UIState.ActiveDialog))) return;
        if (!_host.CheckAccess()) { _host.Post(Look); return; }
        Look();
    }

    // Asks about the line waiting, once nothing else is shown: not while a field opens (the line is chosen by its open
    // steps, before the field's own notices), never over another dialog and not while AutoSteer is on.
    private void Look()
    {
        OwnerThread.Assert(_host, "The line whose nudge is asked about");
        if (!_started || _waiting is not { } track || _ui.IsBusy || _ui.IsDialogOpen) return;
        double width = WidthInUse;
        if (!ReferenceEquals(_field.ActiveTrack, track) || NudgeNobodyMayHaveMade(track, width) is not double nudge)
        {
            _waiting = null; // another line chosen since, or this one given a width (another implement, a save)
            return;
        }
        if (_pipeline.IsAutoSteerEngaged)
        {
            // Not over the map while it steers: it waits for AutoSteer off (the next cycle that says so looks again)
            Interlocked.Exchange(ref _heldByAutoSteer, 1);
            if (ReferenceEquals(_toldHeld, track)) return;
            _toldHeld = track;
            _logger.LogInformation("[Guidance] Line '{Name}' chosen with a nudge nobody may have made ({Nudge} m in passes of {Width} m): asked once AutoSteer is off",
                track.Name, Metres(nudge), Metres(width));
            Notice?.Invoke($"Line {track.Name} may have a nudge nobody made ({Amount(nudge)}): you will be asked about it once AutoSteer is off.");
            return;
        }
        _waiting = null;
        // The width in use kept beside the number, as the next save keeps it: the pass and the nudge read the same, and
        // the line, kept, is not asked about again (the save writes the active line's only: another chosen before it
        // left this one with none; Sourcery on fork #649). Remove resets it as the AB line options' reset does.
        var (pass, _) = TrackPassPosition.Read(track, width);
        (track.NudgeDistance, track.PassWidth, track.Nudge) = TrackPassPosition.Keep(pass, nudge, width);
        _logger.LogInformation("[Guidance] Line '{Name}' chosen with a nudge nobody may have made ({Nudge} m in passes of {Width} m, no width kept): asked",
            track.Name, Metres(nudge), Metres(width));
        string tool = string.IsNullOrWhiteSpace(_store.ActiveToolProfileName)
            ? Width(width) : $"{_store.ActiveToolProfileName} ({Width(width)})";
        string message = $"Line {track.Name} was saved before AgOpenWeb kept the width of its passes, and it does not " +
            $"fit the passes of {tool}: {Amount(nudge)} is left over, shown as a nudge. It most likely came from " +
            "another implement's passes. Remove the nudge, or keep it if the line was nudged on purpose.";
        Ask?.Invoke($"Nudge on line {track.Name}", message, "Remove the nudge", "Keep it", () => Remove(track));
    }

    private void Remove(Models.Track.Track track)
    {
        OwnerThread.Assert(_host, "The nudge removed from a line");
        if (!_started) return; // an answer after the backend stopped: nothing joined to reset with (Sourcery on fork #649)
        if (!ReferenceEquals(_field.ActiveTrack, track))
        {
            _logger.LogInformation("[Guidance] Nudge on line '{Name}' not removed: another line is in use now", track.Name);
            return;
        }
        if (_pipeline.IsAutoSteerEngaged)
        {
            _logger.LogInformation("[Guidance] Nudge on line '{Name}' not removed: AutoSteer is on", track.Name);
            Notice?.Invoke($"AutoSteer is on: the nudge on line {track.Name} is kept. Reset it in the AB line options once AutoSteer is off.");
            return;
        }
        _logger.LogInformation("[Guidance] Nudge on line '{Name}' removed by the operator's answer", track.Name);
        ResetNudge?.Invoke(null);
    }

    private string Width(double m) => _store.IsMetric
        ? m.ToString("0.00", CultureInfo.InvariantCulture) + " m"
        : (m / 0.3048).ToString("0.0", CultureInfo.InvariantCulture) + " ft";

    // Never "0": a nudge that shows is 5 mm or more, 1 cm when rounded, and under an inch it is given in tenths
    // (Sourcery on fork #649: 5 to 12 mm read "0 in").
    private string Amount(double m)
    {
        if (_store.IsMetric)
            return Math.Round(Math.Abs(m) * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + " cm";
        double inches = Math.Abs(m) / 0.0254;
        return Math.Round(inches, inches < 1 ? 1 : 0, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + " in";
    }

    private static string Metres(double m) => m.ToString("0.000", CultureInfo.InvariantCulture);
}
