// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Threading.Tasks;
using AgOpenWeb.Services.GeoJson;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.ViewModels;

/// <summary>
/// MainViewModel partial: moving the open field's drawing (fork only). The operator lines the
/// field up with the ground using the Offset Fix (the tractor on the map moves against the
/// drawing), then keeps it in the field: the drawing moves by the opposite of the offset and the
/// offset goes back to 0, so what the map shows is unchanged and is now saved.
/// </summary>
public partial class MainViewModel
{
    /// <summary>The largest move, m. A field drawn on a photo is off by a few metres; more is a slip.</summary>
    public const double MaxFieldMove = 50.0;

    /// <summary>
    /// Move the open field's drawing by (<paramref name="dEasting"/>, <paramref name="dNorthing"/>)
    /// metres (<see cref="GeoJsonFieldService.MoveField"/>) and the Offset Fix by the same, so the
    /// tractor keeps its place on the map. The field is saved, moved on disk and opened again
    /// with its job. Refused with AutoSteer on, a boundary or a path being recorded, or the field
    /// being saved or opened (<see cref="WhyNotMoveField"/>).
    /// </summary>
    public Task RemoteMoveFieldAsync(double dEasting, double dNorthing, bool moveTracks)
    {
        if (IsFieldOpen && (!double.IsFinite(dEasting) || !double.IsFinite(dNorthing))) return Task.CompletedTask;
        if (WhyNotMoveField(dEasting, dNorthing) is { } refused) { ReportFailure(refused); return Task.CompletedTask; }
        string dir = ActiveField!.DirectoryPath, name = CurrentFieldName;
        // Coverage worked with no job would be lost when the field closes: ask first, as Close does.
        if (TryShowUnsavedCoverageGuard(() => _ = MoveFieldCoreAsync(dir, name, dEasting, dNorthing, moveTracks)))
            return Task.CompletedTask;
        return MoveFieldCoreAsync(dir, name, dEasting, dNorthing, moveTracks);
    }

    // Why the open field can't be moved now; null when it can. Asked again once the coverage question is answered.
    private string? WhyNotMoveField(double dEasting, double dNorthing)
    {
        double distance = Math.Sqrt(dEasting * dEasting + dNorthing * dNorthing);
        return !IsFieldOpen || ActiveField is not { DirectoryPath.Length: > 0 } ? "Open a field first"
            : !(distance >= 0.005) ? "Nothing to move: the offset is 0"
            : distance > MaxFieldMove ? $"A field can be moved {MaxFieldMove.ToString("0", CultureInfo.InvariantCulture)} m at most"
            : IsAutoSteerEngaged ? "Turn AutoSteer off before moving the field"
            : IsBoundaryRecording ? "Finish the boundary recording before moving the field"
            // the close keeps the saved tracks only, so a path being recorded was lost (Sourcery on fork #192)
            : IsRecordingPath ? "Stop recording the path before moving the field"
            // a field being saved or opened, by another move too: the two ran into each other (Sourcery on fork #192)
            : State.UI.IsBusy ? "Wait until the field is saved or opened before moving it" : null;
    }

    private async Task MoveFieldCoreAsync(string dir, string name, double dEasting, double dNorthing, bool moveTracks)
    {
        if ((ActiveField?.DirectoryPath == dir ? WhyNotMoveField(dEasting, dNorthing) : "Open a field first") is { } refused)
        { ReportFailure(refused); return; }
        string? task = _jobService.ActiveJob?.TaskName;
        // Opening a field puts the simulator at the field's origin; put it back where it was.
        var simAt = _simulatorService.CurrentPosition;
        double simHeading = _simulatorService.HeadingRadians;

        // Saved first, with the field still open: the close logs a save that fails and goes on, and the field as it
        // was on the disk was moved and opened again without what was not saved (Sourcery on fork #192).
        State.UI.BusyMessage = "Saving field...";
        State.UI.IsBusy = true;
        try
        {
            if (task != null) await Task.Run(() => _coverageMapService.SaveToFile(dir, task));
            if (ActiveField?.DirectoryPath != dir) { ReportFailure("The field was not moved: another field was opened"); return; }
            SaveFieldFiles(ActiveField);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Field] Could not save field {Field}, so it was not moved", name);
            ReportFailure("The field could not be saved, so it was not moved");
            return;
        }
        finally { State.UI.IsBusy = false; }

        await CloseFieldAsync(); // saves the field, its tracks and the job's coverage again, and clears it
        if (IsFieldOpen) { ReportFailure("The field was not moved: another field was opened"); return; } // the operator's
        GeoJsonFieldService.FieldMoveResult? moved = null;
        try
        {
            var m = GeoJsonFieldService.MoveField(dir, dEasting, dNorthing, moveTracks);
            moved = m;
            _logger.LogInformation("[Field] Moved {Field} {Move}: {Boundaries} boundary, {Obstacles} obstacles, {Headland} headland parts, {Tracks} tracks, photo {Photo}",
                name, DescribeMove(dEasting, dNorthing), m.Boundaries, m.Obstacles, m.HeadlandParts, m.Tracks, m.Photo);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[Field] Could not move field {Field}", name); }

        if (task != null) await OpenFieldResumingJobAsync(dir, name, task);
        else await OpenFieldOnlyAsync(dir, name);

        if (simAt.Latitude != 0 || simAt.Longitude != 0)
        { SetSimulatorCoordinates(simAt.Latitude, simAt.Longitude); _simulatorService.SetHeading(simHeading); }

        if (moved is not { } done) { ReportFailure("The field could not be moved; it is as it was"); return; }
        // The tractor keeps its place against the drawing: the offset moves with it, the field open again or not.
        OffsetFixSet(State.Field.DriftEasting + dEasting, State.Field.DriftNorthing + dNorthing);
        // Opened again with its boundary: an open that could not read the field goes on with an empty one, and the
        // move was told as done (Sourcery on fork #192).
        if (ActiveField?.DirectoryPath != dir || done.Boundaries > 0 && CurrentBoundary?.OuterBoundary == null)
            ReportFailure("The field was moved, but it did not open again: open it from the field list");
        // The host's one way to tell the web client something is its failure toast.
        else ReportFailure($"Field moved {DescribeMove(dEasting, dNorthing)}"
            + (moveTracks || !HasTracksOtherThanRecorded() ? "" : "; its tracks stay where they were"));
    }

    private bool HasTracksOtherThanRecorded() => SavedTracks.Any(t => !t.IsRecordedPath && !t.IsContour);

    /// <summary>A move in words, east or west first: "1.20 m east, 0.40 m south".</summary>
    public static string DescribeMove(double dEasting, double dNorthing)
    {
        static string M(double v) => Math.Abs(v).ToString("0.00", CultureInfo.InvariantCulture) + " m";
        var parts = new System.Collections.Generic.List<string>(2);
        if (Math.Abs(dEasting) >= 0.005) parts.Add(M(dEasting) + (dEasting > 0 ? " east" : " west"));
        if (Math.Abs(dNorthing) >= 0.005) parts.Add(M(dNorthing) + (dNorthing > 0 ? " north" : " south"));
        return string.Join(", ", parts);
    }
}
