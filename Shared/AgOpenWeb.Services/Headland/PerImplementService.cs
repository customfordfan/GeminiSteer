// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Headland;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Headland;

/// <summary>
/// Each implement keeps its own headland, U-turn skip choice and chosen line in each field (fork only; Fork Extras ›
/// <i>Headland, U-turn skip and line kept per implement</i>, <see cref="ForkExtra.PerImplement"/>). The field's own
/// files hold one of each, the implement's in use: the headland (<c>HeadlandSegments.json</c> and
/// <c>field.geojson</c>'s headland line), the skip (<c>UTurnSkip.json</c>, only while Fork Extras › <i>U-turn skip kept
/// per field</i> is on) and the line (<c>ActiveTrack.txt</c>), so the view model, the pipeline and other programs read
/// them as before; <see cref="PerImplementFile"/> keeps a copy for each implement (tool profile, by name) and names
/// the one the files hold. When the field opens with another implement, or another tool profile is loaded with the
/// field open, the files' are first kept as the implement's that had them, then the new implement's own are put in
/// the files. An implement with none of its own yet keeps the ones in use, and is offered a headland in whole passes
/// of its width (<see cref="HeadlandForImplement"/>) when the headland is along the passes or the whole boundary. The
/// lines themselves are the field's, for every implement: only which one is chosen is the implement's.
///
/// A tester sowed with the 3 m drill on the headland he had made with the 8 m sprayer, 24 m at the ends and 8 m at the
/// sides: 2 2/3 of the drill's passes at the sides, and the south end poor (Eucaliptal, 3 Dec 2026).
///
/// <para><b>Thread.</b> The host loop owns its state (the field open, the implement whose things its files hold, the
/// offer still to make): the field service raises <see cref="IFieldService.ActiveFieldChanged"/> there (the view
/// model's field open and close steps), the store's tool profile changes there (the profile commands come from the web
/// wiring on the host loop), and the backend joins <see cref="OnFieldLoaded"/> to the view model's last open step.
/// <see cref="Notice"/>, <see cref="Ask"/> and <see cref="Changed"/> are raised there too, and the answer to a question
/// comes back there from the view model's dialog. <see cref="IGpsPipelineService.IsAutoSteerEngaged"/> is read from
/// there, as the Fork Extras service reads it. Debug and test builds fail a call from another thread. Nothing is
/// watched while the headland is edited, the skip pressed or a line chosen: the files are always the latest of the
/// implement they hold, and are kept for it when they are about to hold another's, and when the field closes.</para>
/// </summary>
public sealed class PerImplementService
{
    private readonly IFieldService _fields;
    private readonly ConfigurationStore _store;
    private readonly IGpsPipelineService _pipeline;
    private readonly IUiDispatcher _host;
    private readonly ILogger<PerImplementService> _logger;

    private string? _dir;          // the open field's folder
    private string _tool = "";     // the tool profile last seen in use
    private bool _offerPending;    // the implement has no headland of its own here: offered once the field is loaded
    private bool _wasOn;           // the extra as last seen
    private bool _started;

    public PerImplementService(IFieldService fields, ConfigurationStore store, IGpsPipelineService pipeline,
        IUiDispatcher host, ILogger<PerImplementService> logger)
    {
        _fields = fields;
        _store = store;
        _pipeline = pipeline;
        _host = host;
        _logger = logger;
    }

    /// <summary>What the operator is told, as a toast (the backend joins it to the view model's).</summary>
    public event Action<string>? Notice;

    /// <summary>A question for the operator: title, message, the button that takes the offer, the one that keeps the
    /// headland in use, and what taking it does (the backend joins it to the view model's confirmation dialog).</summary>
    public event Action<string, string, string, string, Action>? Ask;

    /// <summary>The field's files hold another implement's headland, skip or line now: the view model reads them
    /// again.</summary>
    public event Action? Changed;

    private bool IsOn => _store.ForkExtras.IsOn(ForkExtra.PerImplement);

    // The skip is the field's only with that extra on: off, it is in memory only (official) and not touched here.
    private bool SkipPerField => _store.ForkExtras.IsOn(ForkExtra.UTurnSkipPerField);

    public void Start()
    {
        if (_started) return;
        _started = true;
        _tool = _store.ActiveToolProfileName ?? "";
        _wasOn = IsOn;
        _fields.ActiveFieldChanged += OnActiveFieldChanged;
        _store.PropertyChanged += OnStoreChanged;
        _store.ForkExtras.PropertyChanged += OnExtrasChanged;
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _fields.ActiveFieldChanged -= OnActiveFieldChanged;
        _store.PropertyChanged -= OnStoreChanged;
        _store.ForkExtras.PropertyChanged -= OnExtrasChanged;
    }

    /// <summary>The field is loaded (the view model's last open step): an implement with no headland of its own in
    /// it is offered one now, after everything else the field opening says.</summary>
    public void OnFieldLoaded(Field? field)
    {
        OwnerThread.Assert(_host, "The headland offered to an implement");
        if (!_offerPending || _dir == null || field?.DirectoryPath != _dir) return;
        _offerPending = false;
        if (IsOn) Offer(_dir, _tool);
    }

    private void OnActiveFieldChanged(object? sender, Field? field)
    {
        OwnerThread.Assert(_host, "The field whose headland, skip and line are kept per implement");
        _tool = _store.ActiveToolProfileName ?? "";
        if (field == null || string.IsNullOrEmpty(field.DirectoryPath))
        {
            // Closed: the files are final, kept as the implement's they hold.
            if (_dir != null && IsOn) KeepForHolder(_dir, _tool);
            _dir = null;
            _offerPending = false;
            return;
        }
        _dir = field.DirectoryPath;
        _offerPending = false;
        // Before the view model reads them (its next open steps): the files get this implement's.
        if (IsOn) PutInField(_dir, _tool, inUseUntilNow: null, opening: true);
    }

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConfigurationStore.ActiveToolProfileName)) return;
        OwnerThread.Assert(_host, "The implement whose headland, skip and line a field holds");
        string was = _tool;
        _tool = _store.ActiveToolProfileName ?? "";
        if (_dir == null || !IsOn || SameName(was, _tool)) return;
        _offerPending = false;
        // A field whose files name no implement yet holds the one in use until now: made or opened with it.
        if (PutInField(_dir, _tool, inUseUntilNow: was, opening: false)) Changed?.Invoke();
        if (_offerPending)
        {
            _offerPending = false;
            Offer(_dir, _tool);
        }
    }

    // The extra switched with a field open (Sourcery on fork #480). Off: the files' are kept as their holder's and the
    // file names no holder, as the field's files are then every implement's (edited by whoever is in use). On: nothing in
    // the field changes under the operator, and what it holds is kept as the implement's in use, its own from now. Left
    // to the next switch, edits made with the extra off were kept as the implement named before it went off.
    private void OnExtrasChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or nameof(ForkExtrasConfig.Off))) return;
        bool on = IsOn;
        if (on == _wasOn) return;
        OwnerThread.Assert(_host, "The headland, skip and line kept per implement, switched on or off");
        _wasOn = on;
        _offerPending = false;
        if (_dir == null) return;
        if (on) TakeAsInUse(_dir, _store.ActiveToolProfileName ?? "");
        else KeepForHolder(_dir, _tool, forget: true);
    }

    // What the field's files hold now.
    private sealed record InField(ImplementHeadland Headland, UTurnSkipFileService.Choice? Skip, string? Line);

    private InField ReadInField(string dir) => new(
        ReadField(dir),
        SkipPerField ? UTurnSkipFileService.Load(dir) : null,
        ReadLine(dir));

    private void Keep(System.Text.Json.Nodes.JsonObject root, string implement, InField now)
    {
        PerImplementFile.SetHeadland(root, implement, now.Headland);
        if (now.Skip is { } skip) PerImplementFile.SetSkip(root, implement, skip);
        PerImplementFile.SetLine(root, implement, now.Line);
    }

    // The files' kept as their holder's, then the implement's own put in them. True when the files changed.
    // The holder is the one the file names, else the implement in use until now (a tool profile loaded with the field
    // open); a field opened with no implement named (a field from before, a headland made since it was opened with this
    // build's file missing) has its things taken as the opening implement's.
    private bool PutInField(string dir, string tool, string? inUseUntilNow, bool opening)
    {
        if (string.IsNullOrEmpty(tool)) return false;
        try
        {
            if (GeoJsonFieldService.IsNewerFormat(dir)) return false; // nothing is written to a newer build's field
            if (PerImplementFile.Load(dir) is not { } root)
            {
                _logger.LogWarning("[Implement] {File} in {Dir} does not read: nothing is kept per implement here",
                    PerImplementFile.FileName, dir);
                return false;
            }
            var holder = PerImplementFile.Holder(root)
                ?? (string.IsNullOrEmpty(inUseUntilNow) ? null : inUseUntilNow);
            var now = ReadInField(dir);
            if (holder != null && SameName(holder, tool)) return false; // the files are this implement's already
            if (holder != null) Keep(root, holder, now);

            var told = new List<string>();
            bool changed = false;
            // What puts back what the files held when a write fails part way (Sourcery on fork #480): left half written,
            // the next switch kept the mix as the holder's, which the file still names.
            var undo = new List<Action>();
            try
            {
                var own = PerImplementFile.Headland(root, tool);
                if (own != null)
                {
                    if (!Same(own, now.Headland))
                    {
                        undo.Add(() => WriteField(dir, now.Headland));
                        WriteField(dir, own);
                        changed = true;
                        told.Add($"headland {Describe(own)}");
                    }
                }
                else if (!now.Headland.IsNone)
                {
                    _offerPending = true; // it keeps the one in use, and is offered its own
                    _logger.LogInformation("[Headland] {Tool} has no headland of its own in this field: it keeps {Holder}'s ({What})",
                        tool, holder ?? "the field's", Describe(now.Headland));
                }

                if (now.Skip is { } skipNow && PerImplementFile.Skip(root, tool) is { } ownSkip && ownSkip != skipNow)
                {
                    if (UTurnSkipFileService.Save(dir, ownSkip))
                    {
                        undo.Add(() => UTurnSkipFileService.Save(dir, skipNow));
                        changed = true;
                        told.Add($"U-turn skip {DescribeSkip(ownSkip)}");
                    }
                    else _logger.LogWarning("[Implement] Could not write {Tool}'s U-turn skip in {Dir}", tool, dir);
                }

                if (PerImplementFile.Line(root, tool) is { } ownLine && !string.Equals(ownLine, now.Line, StringComparison.Ordinal))
                {
                    if (!LineInField(dir, ownLine))
                    {
                        // Renamed or deleted since it was this implement's (Sourcery on fork #481): the view model would find
                        // no such line and keep the one in use while the operator was told the implement's was put in. The line
                        // in use is kept, as for an implement with none of its own, and the name is forgotten.
                        PerImplementFile.SetLine(root, tool, null);
                        told.Add($"line {now.Line ?? "none"} kept (its own, {ownLine}, is no longer in the field)");
                    }
                    else if (!opening && _pipeline.IsAutoSteerEngaged)
                    {
                        // The line under the tractor is never changed by a profile loaded while AutoSteer steers: the one
                        // in use becomes this implement's at the next switch.
                        told.Add($"line {now.Line ?? "none"} kept while AutoSteer is on (its own: {ownLine})");
                    }
                    else
                    {
                        undo.Add(() => WriteLine(dir, now.Line));
                        WriteLine(dir, ownLine);
                        changed = true;
                        told.Add($"line {ownLine}");
                    }
                }

                // A field with nothing of its own and nothing kept is left without the file.
                if (own != null || holder != null || !now.Headland.IsNone || PerImplementFile.Exists(dir))
                {
                    PerImplementFile.SetHolder(root, tool);
                    PerImplementFile.Save(dir, root);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PutBack(undo, dir, tool);
                throw;
            }

            if (told.Count > 0)
            {
                string what = string.Join("; ", told);
                _logger.LogInformation("[Implement] {Tool}'s own put in the field: {What}; {Holder}'s kept",
                    tool, what, holder ?? "the field's");
                Notice?.Invoke($"{tool} in this field: {what}");
            }
            return changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[Implement] Could not put {Tool}'s own in {Dir}: {Message}", tool, dir, ex.Message);
            return false;
        }
    }

    // The files as they were before a switch that failed part way, the last write first, each on its own (the one that
    // failed may fail again).
    private void PutBack(List<Action> undo, string dir, string tool)
    {
        if (undo.Count == 0) return;
        string? failed = null;
        for (int i = undo.Count - 1; i >= 0; i--)
        {
            try { undo[i](); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed ??= ex.Message; }
        }
        if (failed == null)
        {
            _logger.LogWarning("[Implement] {Tool}'s own not put in {Dir}: what the field held is put back", tool, dir);
            return;
        }
        _logger.LogError("[Implement] {Tool}'s own not put in {Dir}, and what the field held could not all be put back: {Message}",
            tool, dir, failed);
        Notice?.Invoke($"{tool}'s own headland, skip or line could not be put in this field, and the field's may be mixed: check the headland and the line");
    }

    // The extra switched on with the field open: what its files hold is the implement's in use, its own from now.
    private void TakeAsInUse(string dir, string tool)
    {
        if (string.IsNullOrEmpty(tool)) return;
        try
        {
            if (GeoJsonFieldService.IsNewerFormat(dir)) return;
            if (PerImplementFile.Load(dir) is not { } root) return;
            var now = ReadInField(dir);
            if (!PerImplementFile.Exists(dir) && now.Headland.IsNone) return;
            Keep(root, tool, now);
            PerImplementFile.SetHolder(root, tool);
            PerImplementFile.Save(dir, root);
            _logger.LogInformation("[Implement] Kept per implement from now: what the field holds is {Tool}'s ({What})",
                tool, Describe(now.Headland));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[Implement] Could not keep what {Dir} holds as {Tool}'s: {Message}", dir, tool, ex.Message);
        }
    }

    // The field closes: its files' kept as the implement's they hold (the one the file names, else the one in use: a
    // headland made since a field with none was opened). A field with no headland and no file is left without. With
    // forget, the file then names no holder (the extra switched off).
    private void KeepForHolder(string dir, string tool, bool forget = false)
    {
        try
        {
            if (GeoJsonFieldService.IsNewerFormat(dir)) return;
            if (PerImplementFile.Load(dir) is not { } root) return;
            var now = ReadInField(dir);
            if (!PerImplementFile.Exists(dir) && now.Headland.IsNone) return;
            var holder = PerImplementFile.Holder(root) ?? (string.IsNullOrEmpty(tool) ? null : tool);
            if (holder == null) return;
            Keep(root, holder, now);
            if (forget) PerImplementFile.ForgetHolder(root);
            else PerImplementFile.SetHolder(root, holder);
            PerImplementFile.Save(dir, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[Implement] Could not keep what {Dir} holds: {Message}", dir, ex.Message);
        }
    }

    // The implement keeps the headland in use (it is its own now); one along the passes or the whole boundary is
    // offered in whole passes of its width when that is another headland.
    private void Offer(string dir, string tool)
    {
        var current = ReadField(dir);
        if (current.IsNone) return;
        int at = WholeBoundarySegment(current);
        if (at < 0)
        {
            Notice?.Invoke($"{tool} has no headland of its own in this field yet: it keeps the one in use. " +
                $"A change in Field Builder › Headland is kept for {tool}.");
            return;
        }
        var seg = current.Segments[at];
        double passWidth = Math.Max(_store.ActualToolWidth - _store.Tool.Overlap, 0.1);
        var offer = HeadlandForImplement.Offer(passWidth, _store.Guidance.UTurnRadius, _store.Guidance.UTurnDistanceFromBoundary);
        bool along = seg.Type == HeadlandSegmentType.AlongPasses;
        if (HeadlandForImplement.Same(seg.Offset, offer.Ends) && (!along || HeadlandForImplement.Same(seg.SideOffset, offer.Sides)))
            return; // it is that headland already

        string inUse = along ? $"{M(seg.Offset)} at the pass ends and {M(seg.SideOffset)} at the sides" : $"{M(seg.Offset)} all round";
        string offered = along
            ? $"{M(offer.Ends)} at the pass ends ({Passes(offer.EndPasses)}) and {M(offer.Sides)} at the sides (1 pass)"
            : $"{M(offer.Ends)} all round ({Passes(offer.EndPasses)})";
        string message = $"{tool} has no headland of its own in this field yet. The one in use: {inUse}. " +
            $"For this implement, in passes of {M(passWidth)} with a U-turn radius of {M(_store.Guidance.UTurnRadius)} and " +
            $"{M(_store.Guidance.UTurnDistanceFromBoundary)} from the boundary: {offered}. " +
            $"Either way it is kept for {tool}, and can be changed in Field Builder › Headland.";
        string use = along ? $"Use {M(offer.Ends)} and {M(offer.Sides)}" : $"Use {M(offer.Ends)}";
        string keep = along ? $"Keep {M(seg.Offset)} and {M(seg.SideOffset)}" : $"Keep {M(seg.Offset)}";
        _logger.LogInformation("[Headland] Offered to {Tool}: {Offered} (in use: {InUse})", tool, offered, inUse);
        Ask?.Invoke($"Headland for {tool}", message, use, keep, () => TakeOffer(dir, tool, offer));
    }

    private void TakeOffer(string dir, string tool, HeadlandForImplement.Widths offer)
    {
        OwnerThread.Assert(_host, "The headland offered to an implement");
        if (_dir != dir || !SameName(_tool, tool) || !IsOn)
        {
            Notice?.Invoke("The headland was not changed: another field or implement is in use since it was offered");
            return;
        }
        try
        {
            var current = ReadField(dir);
            int at = WholeBoundarySegment(current);
            if (at < 0) return;
            var seg = current.Segments[at];
            seg.Offset = offer.Ends;
            if (seg.Type == HeadlandSegmentType.AlongPasses) seg.SideOffset = offer.Sides;
            HeadlandSegmentFileService.Save(dir, current.Segments);
            _logger.LogInformation("[Headland] {Tool} took the headland offered: {What}", tool, Describe(current));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[Headland] Could not write the headland offered to {Tool}: {Message}", tool, ex.Message);
            return;
        }
        Changed?.Invoke(); // the view model builds it on the boundary and saves its line
    }

    /// <summary>The field's headland as its files hold it.</summary>
    public static ImplementHeadland ReadField(string dir)
    {
        var segments = HeadlandSegmentFileService.Load(dir);
        var path = GeoJsonFieldService.LoadHeadlandLine(dir).Tracks.FirstOrDefault(t => t.TrackPoints.Count > 0);
        return new ImplementHeadland(segments, path?.TrackPoints.ToList(), path?.MoveDistance ?? 0);
    }

    private static void WriteField(string dir, ImplementHeadland h)
    {
        HeadlandSegmentFileService.Save(dir, h.Segments);
        var line = new HeadlandLine();
        if (h.Line is { Count: > 0 } points)
            line.Tracks.Add(new HeadlandPath { Name = "Headland", TrackPoints = points.ToList(), MoveDistance = h.Distance });
        GeoJsonFieldService.SaveHeadlandLine(dir, line);
    }

    // Whether the field has the line, as the view model looks for the line chosen (RestoreLastUsedTrack): a visible track
    // of that name in field.geojson.
    private static bool LineInField(string dir, string name) =>
        GeoJsonFieldService.LoadTracks(dir).Any(t => t.IsVisible && t.Name == name);

    // The line chosen in the field (the view model's ActiveTrack.txt), or null for none.
    private static string? ReadLine(string dir)
    {
        var path = Path.Combine(dir, PerImplementFile.ChosenLineFileName);
        if (!File.Exists(path)) return null;
        var name = File.ReadAllText(path).Trim();
        return name.Length > 0 ? name : null;
    }

    // None chosen is no file, as the view model leaves it.
    private static void WriteLine(string dir, string? name)
    {
        var path = Path.Combine(dir, PerImplementFile.ChosenLineFileName);
        if (name == null) File.Delete(path);
        else File.WriteAllText(path, name);
    }

    // The whole headland the field's files hold: segments, line (headings too) and distance (Sourcery on fork #480:
    // the same points with another distance were taken for the same, and the field kept the other's).
    private static bool Same(ImplementHeadland a, ImplementHeadland b)
    {
        if (HeadlandSegmentFileService.Serialize(a.Segments) != HeadlandSegmentFileService.Serialize(b.Segments)) return false;
        if (Math.Abs(a.Distance - b.Distance) > 0.001) return false;
        var la = a.Line ?? new(); var lb = b.Line ?? new();
        if (la.Count != lb.Count) return false;
        for (int i = 0; i < la.Count; i++)
            if (Math.Abs(la[i].Easting - lb[i].Easting) > 0.001 || Math.Abs(la[i].Northing - lb[i].Northing) > 0.001
                || Math.Abs(la[i].Heading - lb[i].Heading) > 1e-4) return false;
        return true;
    }

    // The one segment that runs round the whole boundary (Whole Boundary, Along the Passes), or -1.
    private static int WholeBoundarySegment(ImplementHeadland h)
    {
        int at = -1;
        for (int i = 0; i < h.Segments.Count; i++)
        {
            if (h.Segments[i].Type is not (HeadlandSegmentType.Boundary or HeadlandSegmentType.AlongPasses)) continue;
            if (at >= 0) return -1;
            at = i;
        }
        return at;
    }

    /// <summary>The headland in a few words, for the operator and the log.</summary>
    public static string Describe(ImplementHeadland h)
    {
        if (h.IsNone) return "none";
        int at = WholeBoundarySegment(h);
        int others = h.Segments.Count - (at >= 0 ? 1 : 0);
        string more = others > 0 ? $", and {others} line(s) drawn per edge" : "";
        if (at >= 0)
        {
            var s = h.Segments[at];
            return s.Type == HeadlandSegmentType.AlongPasses
                ? $"{M(s.Offset)} at the pass ends, {M(s.SideOffset)} at the sides{more}"
                : $"{M(s.Offset)} all round{more}";
        }
        return h.Segments.Count > 0 ? $"{h.Segments.Count} line(s) drawn per edge" : "a headland line";
    }

    /// <summary>The skip choice in a few words, as the skip button names its modes.</summary>
    public static string DescribeSkip(UTurnSkipFileService.Choice c) => c.Mode switch
    {
        1 => $"Alternative, {Rows(c.Rows)}",
        2 => $"Ignore worked tracks, {Rows(c.Rows)}",
        _ => "Normal",
    };

    private static string Rows(int n) => n == 1 ? "1 row" : $"{n} rows";
    private static string M(double metres) => metres.ToString("0.##", CultureInfo.InvariantCulture) + " m";
    private static string Passes(int n) => n == 1 ? "1 pass" : $"{n} passes";
    private static bool SameName(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
