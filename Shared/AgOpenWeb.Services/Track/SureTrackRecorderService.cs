// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// Default <see cref="IImplementPoseSource"/>: the implement's place from <see cref="IToolPositionService"/>'s lock-free
/// snapshot, turned about the pin by the turn the control tick places the sections by
/// (<see cref="Implement.ImplementSectionHeading.PlacedRad"/>), so with a trailed implement's own receiver followed the
/// rows are recorded where the implement really ran, as the coverage is painted; without one, the model's place.
/// Any thread; nothing kept.
/// </summary>
public sealed class ToolPositionImplementPoseSource : IImplementPoseSource
{
    private readonly IToolPositionService _toolPositionService;
    private readonly Implement.ImplementSectionHeading? _implementHeading;

    public ToolPositionImplementPoseSource(IToolPositionService toolPositionService,
        Implement.ImplementSectionHeading? implementHeading = null)
    {
        _toolPositionService = toolPositionService;
        _implementHeading = implementHeading;
    }

    /// <summary>The turn the rows are placed by, null for the model's place always.</summary>
    public Implement.ImplementSectionHeading? ImplementHeading => _implementHeading;

    public ImplementPose GetCurrentPose()
    {
        var pos = _toolPositionService.ToolPosition;
        double heading = _toolPositionService.ToolHeading;
        bool ready = _toolPositionService.IsToolPositionReady;
        double turn = _implementHeading?.PlacedRad ?? 0;
        if (turn == 0) return new ImplementPose(pos.Easting, pos.Northing, heading, ready);
        var pin = _toolPositionService.HitchPosition;
        var (e, n, h) = Models.GPS.ImplementSectionPlacement.TurnAboutPin(pin.Easting, pin.Northing,
            pos.Easting, pos.Northing, heading, turn);
        return new ImplementPose(e, n, h, ready);
    }
}

/// <summary>
/// Records individual finite <see cref="TrackType.Row"/> paths for every row unit on a planter
/// or strip-till bar during a source pass (Phase 3 of PR #292 / Issue #954). The rows are the implement's own, from its
/// sections (<see cref="ImplementRows"/>): each lies where its section does and is recorded while that section is on.
///
/// Threading: owned by the host loop (called from the UI/host GPS-result handler and user
/// Start/Stop commands). Completely decoupled from <c>GuidanceStep</c> / <c>PoseStep</c>.
/// </summary>
public sealed class SureTrackRecorderService : ISureTrackRecorderService
{
    private const double MinSampleSpacingMeters = 0.75;
    private const double MinSampleSpacingSq = MinSampleSpacingMeters * MinSampleSpacingMeters;
    private const double MinRowLengthMeters = 5.0;
    private const double SimplifyToleranceMeters = 0.02;

    private readonly ConfigurationStore _configStore;
    private readonly IImplementPoseSource _poseSource;
    private readonly ISectionControlService _sectionControlService;

    private bool _isRecording;
    private string? _rowSetId;
    private string? _startedAtId; // the second the last set was begun in, and how many were begun in it
    private int _startsInSecond;
    private string? _rowSetName;
    private int _rowCount;
    private int _rowsPerSection = 1;
    private double _rowSpacing;
    private double _lateralOffset;
    private double _longitudinalOffset;
    private int _currentPassIndex;
    private bool _wasAnyRowActive;
    private int _completedRowCount;
    private List<Vec3>[] _activeBuffers = Array.Empty<List<Vec3>>();

    public SureTrackRecorderService(
        ConfigurationStore configStore,
        IImplementPoseSource poseSource,
        ISectionControlService sectionControlService)
    {
        _configStore = configStore;
        _poseSource = poseSource;
        _sectionControlService = sectionControlService;
    }

    public bool IsRecording => _isRecording;
    public string? ActiveRowSetId => _rowSetId;
    public string? ActiveRowSetName => _rowSetName;
    public int CompletedRowCount => _completedRowCount;
    public int CurrentPassIndex => _currentPassIndex;

    public void Start(string? rowSetName = null)
    {
        var tool = _configStore.Tool;
        _rowCount = ImplementRows.Count(_configStore);
        _rowsPerSection = Math.Max(1, tool.RowsPerSection);
        _rowSpacing = ImplementRows.Spacing(_configStore);
        _lateralOffset = tool.SureTrackRowLateralOffset;
        _longitudinalOffset = tool.SureTrackRowLongitudinalOffset;

        // Named by the second it began: one begun in the same second as the last is a set of its own too.
        string id = $"ap-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        _startsInSecond = string.Equals(id, _startedAtId, StringComparison.Ordinal) ? _startsInSecond + 1 : 1;
        _startedAtId = id;
        _rowSetId = _startsInSecond == 1 ? id : $"{id}-{_startsInSecond}";
        _rowSetName = string.IsNullOrWhiteSpace(rowSetName)
            ? $"SureTrack {_rowCount}R ({_rowSpacing * 100.0:F0} cm)"
            : rowSetName.Trim();

        _currentPassIndex = 1;
        _wasAnyRowActive = false;
        _completedRowCount = 0;
        _activeBuffers = new List<Vec3>[_rowCount];
        for (int i = 0; i < _rowCount; i++)
            _activeBuffers[i] = new List<Vec3>(128);

        _isRecording = true;
    }

    public IReadOnlyList<TrackModel> Sample()
    {
        if (!_isRecording)
            return Array.Empty<TrackModel>();

        var pose = _poseSource.GetCurrentPose();
        if (!pose.IsReady)
            return Array.Empty<TrackModel>();

        var sections = _sectionControlService.SectionStates;
        int numSections = Math.Min(_sectionControlService.NumSections, sections.Count);

        double sinH = Math.Sin(pose.HeadingRadians);
        double cosH = Math.Cos(pose.HeadingRadians);

        double workSide = _sectionControlService.WorkSideShift;
        List<TrackModel>? finalized = null;
        bool anyActiveNow = false;

        for (int i = 0; i < _rowCount; i++)
        {
            int s = i / _rowsPerSection;
            bool rowOn = s < numSections && sections[s].IsOn;

            var buf = _activeBuffers[i];
            if (rowOn)
            {
                anyActiveNow = true;
                double yi = workSide + _lateralOffset
                    + ImplementRows.Across(sections[s].PositionLeft, sections[s].PositionRight, i % _rowsPerSection, _rowsPerSection);
                double e = pose.Easting + _longitudinalOffset * sinH + yi * cosH;
                double n = pose.Northing + _longitudinalOffset * cosH - yi * sinH;

                if (buf.Count == 0)
                {
                    buf.Add(new Vec3(e, n, pose.HeadingRadians));
                }
                else
                {
                    var last = buf[^1];
                    double de = e - last.Easting;
                    double dn = n - last.Northing;
                    if (de * de + dn * dn >= MinSampleSpacingSq)
                        buf.Add(new Vec3(e, n, pose.HeadingRadians));
                }
            }
            else if (buf.Count > 0)
            {
                if (TryFinalizeBuffer(buf, i) is { } track)
                {
                    finalized ??= new List<TrackModel>();
                    finalized.Add(track);
                }
                buf.Clear();
            }
        }

        if (_wasAnyRowActive && !anyActiveNow)
            _currentPassIndex++;
        _wasAnyRowActive = anyActiveNow;

        return finalized ?? (IReadOnlyList<TrackModel>)Array.Empty<TrackModel>();
    }

    public IReadOnlyList<TrackModel> Stop()
    {
        if (!_isRecording)
            return Array.Empty<TrackModel>();

        var finalized = new List<TrackModel>();
        for (int i = 0; i < _activeBuffers.Length; i++)
        {
            var buf = _activeBuffers[i];
            if (buf.Count > 0 && TryFinalizeBuffer(buf, i) is { } track)
                finalized.Add(track);
            buf.Clear();
        }

        _isRecording = false;
        _wasAnyRowActive = false;
        return finalized;
    }

    public void Reset()
    {
        _isRecording = false;
        _rowSetId = null;
        _rowSetName = null;
        _currentPassIndex = 0;
        _wasAnyRowActive = false;
        _completedRowCount = 0;
        _activeBuffers = Array.Empty<List<Vec3>>();
    }

    private TrackModel? TryFinalizeBuffer(List<Vec3> raw, int rowIndexInPass)
    {
        if (raw.Count < 2)
            return null;

        double length = PolylineLength(raw);
        if (length < MinRowLengthMeters)
            return null;

        var simplified = SimplifyDouglasPeucker(raw, SimplifyToleranceMeters);
        var withHeadings = CurveProcessing.CalculateHeadings(simplified);

        _completedRowCount++;
        var meta = new RowMetadata(
            _rowSetId!,
            _rowSetName!,
            _rowSpacing,
            _currentPassIndex,
            rowIndexInPass,
            _rowCount);

        string name = $"{_rowSetName} P{_currentPassIndex} R{rowIndexInPass + 1}";
        return TrackModel.FromRow(name, withHeadings, meta);
    }

    private static double PolylineLength(List<Vec3> pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            double de = pts[i].Easting - pts[i - 1].Easting;
            double dn = pts[i].Northing - pts[i - 1].Northing;
            len += Math.Sqrt(de * de + dn * dn);
        }
        return len;
    }

    /// <summary>
    /// Ramer-Douglas-Peucker simplification preserving exact start and end points.
    /// </summary>
    public static List<Vec3> SimplifyDouglasPeucker(List<Vec3> pts, double tolerance)
    {
        if (pts.Count <= 2 || tolerance <= 0)
            return new List<Vec3>(pts);

        var keep = new bool[pts.Count];
        keep[0] = true;
        keep[^1] = true;

        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, pts.Count - 1));
        double tolSq = tolerance * tolerance;

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end - start <= 1) continue;

            var a = pts[start];
            var b = pts[end];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double lenSq = dx * dx + dy * dy;

            double maxDistSq = -1;
            int maxIdx = -1;
            for (int i = start + 1; i < end; i++)
            {
                var p = pts[i];
                double distSq;
                if (lenSq < 1e-12)
                {
                    double ex = p.Easting - a.Easting;
                    double ey = p.Northing - a.Northing;
                    distSq = ex * ex + ey * ey;
                }
                else
                {
                    double t = Math.Clamp(((p.Easting - a.Easting) * dx + (p.Northing - a.Northing) * dy) / lenSq, 0.0, 1.0);
                    double px = a.Easting + t * dx;
                    double py = a.Northing + t * dy;
                    double ex = p.Easting - px;
                    double ey = p.Northing - py;
                    distSq = ex * ex + ey * ey;
                }

                if (distSq > maxDistSq)
                {
                    maxDistSq = distSq;
                    maxIdx = i;
                }
            }

            if (maxIdx >= 0 && maxDistSq > tolSq)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var result = new List<Vec3>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
            if (keep[i]) result.Add(pts[i]);
        return result;
    }
}
