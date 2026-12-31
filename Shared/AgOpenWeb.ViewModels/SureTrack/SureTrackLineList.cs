// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.ViewModels.SureTrack;

/// <summary>
/// SureTrack in the "show all lines" view (fork only). The view shows the kind of line in use and no other (T, 30 Dec
/// 2026): with SureTrack lines in use only those, with AB lines, curves or contour in use none of them, whether a job is
/// still switched on or not. The passes made from the job are in no list of the field's; one picked is the pass chosen.
///
/// <para><b>Thread.</b> The host loop's: built and picked from web commands posted there.</para>
/// </summary>
public sealed class SureTrackLineList
{
    /// <summary>One pass in the view. <paramref name="Index"/> is below 0, so it is never a place in the field's list.</summary>
    public sealed record Line(int Index, Track Track, bool Active);

    /// <summary>What the view shows while SureTrack lines are in use: the passes and, with a saved row the line chosen
    /// (<paramref name="SavedRows"/>), the rows saved with the field.</summary>
    public sealed record Lines(IReadOnlyList<Line> Passes, bool SavedRows);

    private readonly MainViewModel _vm;
    private readonly SureTrackController _controller;
    private readonly ISureTrackGuidanceService _guidance;
    private Track[] _sent = Array.Empty<Track>(); // the passes of the last list, by index: every screen shows that one

    public SureTrackLineList(MainViewModel vm, SureTrackController controller, ISureTrackGuidanceService guidance)
    {
        _vm = vm;
        _controller = controller;
        _guidance = guidance;
    }

    /// <summary>The SureTrack lines the view shows instead of the field's own; null when they are not in use.</summary>
    public Lines? Build()
    {
        bool savedRow = _vm.SelectedTrack is { IsRow: true } && !_guidance.OwnsTrack(_vm.SelectedTrack);
        bool inUse = !_vm.IsContourModeOn && (savedRow || _controller.OwnsSteering);
        _sent = inUse && _guidance.IsEnabled
            ? _guidance.Refresh(_controller.GuidedRows).Passes.Select(p => p.Track).ToArray()
            : Array.Empty<Track>();
        return inUse
            ? new Lines(_sent.Select((t, i) => new Line(-1 - i, t, ReferenceEquals(t, _vm.SelectedTrack))).ToArray(), savedRow)
            : null;
    }

    /// <summary>The pass picked in the view is the pass chosen (AutoSteer off, asked by the caller).</summary>
    public void Pick(int index)
    {
        if (index < 0 && index >= -_sent.Length && _controller.SelectPass(_sent[-index - 1])) return;
        _vm.ReportFailure("The SureTrack lines have changed. Press Show all lines again.");
    }
}
