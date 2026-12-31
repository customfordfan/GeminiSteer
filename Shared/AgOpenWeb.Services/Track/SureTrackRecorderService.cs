// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// Default <see cref="IImplementPoseSource"/>. With a trailed implement's own receiver followed
/// (<see cref="Implement.ImplementSectionHeading.ReceiverTurnRad"/>), the implement's measured place: turned about the pin
/// as the control tick places the sections, so the rows are recorded where the coverage is painted. With Implement GPS on
/// for a trailed tool and the receiver not followed, the place is lost and no rows are recorded: the source never changes
/// by itself. With Implement GPS off, or a tool that is not trailed, the
/// tractor's pivot and heading, as contour strips were recorded (the rows are then laid across it by the sections, which
/// carry the implement's sideways offset). A trailed implement's calculated place is never recorded. Any thread; nothing
/// kept.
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

    /// <summary>The receiver's turn the rows are placed by, null for the tractor's place always.</summary>
    public Implement.ImplementSectionHeading? ImplementHeading => _implementHeading;

    public ImplementPose GetCurrentPose()
    {
        var tool = _toolPositionService.Pose; // the tool and the tractor of one update
        if (_implementHeading?.ReceiverTurnRad is not { } turn)
            return new ImplementPose(tool.Pivot.Easting, tool.Pivot.Northing, tool.Pivot.Heading, tool.HasPosition,
                FromTractor: true, SourceLost: _implementHeading?.ReceiverMissing == true);
        var pin = _toolPositionService.HitchPosition;
        var (e, n, h) = Models.GPS.ImplementSectionPlacement.TurnAboutPin(pin.Easting, pin.Northing,
            tool.Position.Easting, tool.Position.Northing, tool.Heading, turn);
        // Turned about the pin from the model's heading, which settles over the first metres.
        return new ImplementPose(e, n, h, _toolPositionService.IsToolPositionReady);
    }
}

/// <summary>
/// Follows every row unit of the implement while it works, and gives each row's path when it ends (a finite
/// <see cref="TrackType.Row"/>). The rows are the implement's own, from its sections (<see cref="ImplementRows"/>): each
/// lies where its section does and is followed while that section is on.
/// <para><b>One pass at a time.</b> A pass ends when every section is off. Tillage is often driven with the sections on
/// all the way round the headland: there the implement turning about (<see cref="TurnedAboutDeg"/> within
/// <see cref="TurnWithinM"/>) ends the pass where the turn began, and the next begins once it runs straight again.</para>
/// <para><b>Thread.</b> The host loop's, with <see cref="JobStripsService"/> its one user; it keeps no lock.</para>
/// </summary>
public sealed class SureTrackRecorderService : ISureTrackRecorderService
{
    // Every fix is kept while the implement moves: each says where the row ran, and they are smoothed together.
    private const double MinSampleSpacingMeters = 0.1;
    private const double MinSampleSpacingSq = MinSampleSpacingMeters * MinSampleSpacingMeters;
    private const double MinRowLengthMeters = 5.0;
    /// <summary>A row is smoothed over this far either side of each place (<see cref="CurveProcessing.SmoothAsDriven"/>).</summary>
    private const double SmoothOverM = 5.0;
    /// <summary>The points left out once smoothed: a line through the rest is no further than this from them.</summary>
    internal const double SimplifyToleranceMeters = 0.001;

    /// <summary>The implement turned this far within <see cref="TurnWithinM"/> of travel has turned about: another pass.</summary>
    internal const double TurnedAboutDeg = 135;
    internal const double TurnWithinM = 40;
    // Where the turn began: the last place the heading was still within this of the pass's. And the next pass begins
    // once the heading has kept within it over SteadyM.
    private const double SteadyDeg = 10;
    private const double SteadyM = 10;
    private const double WayStepM = 0.75;

    private readonly ConfigurationStore _configStore;
    private readonly IImplementPoseSource _poseSource;
    private readonly ISectionControlService _sectionControlService;

    private bool _isRecording;
    private string? _rowSetId;
    // The last set's name, whichever recorder began it: the next backend, or a restart within the second, is another.
    private static long s_lastStart;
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
    private List<double>[] _activeAlong = Array.Empty<List<double>>(); // how far the implement had gone at each point
    private readonly Queue<(double Along, double Heading)> _way = new(); // the last TurnWithinM, the heading unwrapped
    private double _along;
    private double _unwrapped;
    private Vec3? _lastPose;
    private bool _turning; // turned about with the sections on: nothing is followed until it runs straight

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

        // Named by the moment it began, which no two share: a job's strips are told apart by it.
        _rowSetId = string.Create(CultureInfo.InvariantCulture, $"ap-{NextStart():yyyyMMdd-HHmmss-fff}");
        _rowSetName = string.IsNullOrWhiteSpace(rowSetName)
            ? $"SureTrack {_rowCount}R ({_rowSpacing * 100.0:F0} cm)"
            : rowSetName.Trim();

        _currentPassIndex = 1;
        _wasAnyRowActive = false;
        _completedRowCount = 0;
        _activeBuffers = new List<Vec3>[_rowCount];
        _activeAlong = new List<double>[_rowCount];
        for (int i = 0; i < _rowCount; i++)
        {
            _activeBuffers[i] = new List<Vec3>(128);
            _activeAlong[i] = new List<double>(128);
        }
        ForgetWay();

        _isRecording = true;
    }

    private static DateTime NextStart()
    {
        long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond, last, next;
        do
        {
            last = Interlocked.Read(ref s_lastStart);
            next = Math.Max(now, last + 1);
        }
        while (Interlocked.CompareExchange(ref s_lastStart, next, last) != last);
        return new DateTime(next * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    private void ForgetWay()
    {
        _way.Clear();
        _along = 0;
        _lastPose = null;
        _turning = false;
    }

    public IReadOnlyList<TrackModel> Sample(bool placeIsGood = true)
    {
        if (!_isRecording)
            return Array.Empty<TrackModel>();

        var pose = _poseSource.GetCurrentPose();
        if (!pose.IsReady)
            return Array.Empty<TrackModel>();

        if (pose.SourceLost) return EndRows(); // no row bridges the gap to where the receiver comes back

        var sections = _sectionControlService.SectionStates;
        int numSections = Math.Min(_sectionControlService.NumSections, sections.Count);

        double sinH = Math.Sin(pose.HeadingRadians);
        double cosH = Math.Cos(pose.HeadingRadians);

        double workSide = _sectionControlService.WorkSideShift;
        List<TrackModel>? finalized = null;
        bool anyActiveNow = false;
        bool anyOn = false;
        for (int s = 0; s < numSections && !anyOn; s++) anyOn = sections[s].IsOn;
        if (!anyOn) ForgetWay();
        else if (FollowWay(pose) is { } turnBegan)
        {
            finalized = new List<TrackModel>();
            for (int i = 0; i < _rowCount; i++) EndRow(i, finalized, turnBegan);
            _currentPassIndex++;
            _wasAnyRowActive = false;
        }

        for (int i = 0; i < _rowCount; i++)
        {
            int s = i / _rowsPerSection;
            bool sectionOn = s < numSections && sections[s].IsOn;
            bool rowOn = sectionOn && placeIsGood && !_turning;

            var buf = _activeBuffers[i];
            if (rowOn)
            {
                anyActiveNow = true;
                double yi = workSide + _lateralOffset
                    + ImplementRows.Across(sections[s].PositionLeft, sections[s].PositionRight, i % _rowsPerSection, _rowsPerSection);
                // The rows' ahead or behind is measured from the implement, so it has no place on the tractor's own.
                double ahead = pose.FromTractor ? 0 : _longitudinalOffset;
                double e = pose.Easting + ahead * sinH + yi * cosH;
                double n = pose.Northing + ahead * cosH - yi * sinH;

                if (buf.Count == 0)
                {
                    buf.Add(new Vec3(e, n, pose.HeadingRadians));
                    _activeAlong[i].Add(_along);
                }
                else
                {
                    var last = buf[^1];
                    double de = e - last.Easting;
                    double dn = n - last.Northing;
                    if (de * de + dn * dn >= MinSampleSpacingSq)
                    {
                        buf.Add(new Vec3(e, n, pose.HeadingRadians));
                        _activeAlong[i].Add(_along);
                    }
                }
            }
            else if (buf.Count > 0)
            {
                finalized ??= new List<TrackModel>();
                EndRow(i, finalized);
            }
        }

        // The pass goes on while a section is on: a place that can't be trusted for a while leaves a gap in its rows.
        if (_wasAnyRowActive && !anyOn) _currentPassIndex++;
        _wasAnyRowActive = anyActiveNow || (_wasAnyRowActive && anyOn);

        return finalized ?? (IReadOnlyList<TrackModel>)Array.Empty<TrackModel>();
    }

    // The rows under way ended where they are, the next begun afresh.
    private IReadOnlyList<TrackModel> EndRows()
    {
        bool any = false;
        foreach (var buffer in _activeBuffers) any |= buffer.Count > 0;
        ForgetWay();
        if (!any) return Array.Empty<TrackModel>();
        var finished = new List<TrackModel>();
        for (int i = 0; i < _activeBuffers.Length; i++) EndRow(i, finished);
        return finished;
    }

    // The implement's way with a section on. When it has turned about, how far along the turn began; null otherwise.
    private double? FollowWay(ImplementPose pose)
    {
        if (_lastPose is { } last)
        {
            double step = Math.Sqrt((pose.Easting - last.Easting) * (pose.Easting - last.Easting)
                + (pose.Northing - last.Northing) * (pose.Northing - last.Northing));
            if (step < MinSampleSpacingMeters) return null; // standing: a receiver's noise is no way driven
            _along += step;
            _unwrapped += Math.IEEERemainder(pose.HeadingRadians - last.Heading, 2 * Math.PI);
        }
        else _unwrapped = pose.HeadingRadians;
        _lastPose = new Vec3(pose.Easting, pose.Northing, pose.HeadingRadians);

        if (_way.Count == 0 || _along - _wayEnd >= WayStepM)
        {
            _way.Enqueue((_along, _unwrapped));
            _wayEnd = _along;
        }
        double keep = _turning ? SteadyM : TurnWithinM;
        while (_way.Count > 1 && _along - _way.Peek().Along > keep) _way.Dequeue();

        const double steady = SteadyDeg * Math.PI / 180, about = TurnedAboutDeg * Math.PI / 180;
        if (_turning)
        {
            if (_along - _way.Peek().Along < SteadyM - 2 * WayStepM) return null;
            foreach (var at in _way)
                if (Math.Abs(at.Heading - _unwrapped) > steady) return null;
            _turning = false;
            return null;
        }

        double? from = null, began = null;
        foreach (var at in _way)
        {
            if (from == null && Math.Abs(at.Heading - _unwrapped) >= about) from = at.Heading;
            if (from is { } heading && Math.Abs(at.Heading - heading) < steady) began = at.Along;
        }
        if (from == null) return null;
        _turning = true;
        _way.Clear();
        _way.Enqueue((_along, _unwrapped));
        _wayEnd = _along;
        return began;
    }

    private double _wayEnd;

    // A row's path ended, cut where <paramref name="end"/> says when the pass ended before now.
    private void EndRow(int row, List<TrackModel> finished, double end = double.MaxValue)
    {
        var buf = _activeBuffers[row];
        var along = _activeAlong[row];
        int keep = buf.Count;
        while (keep > 0 && along[keep - 1] > end) keep--;
        if (keep < buf.Count) buf.RemoveRange(keep, buf.Count - keep);
        if (TryFinalizeBuffer(buf, row) is { } track) finished.Add(track);
        buf.Clear();
        along.Clear();
    }

    public IReadOnlyList<TrackModel> Stop()
    {
        if (!_isRecording)
            return Array.Empty<TrackModel>();

        var finalized = new List<TrackModel>();
        for (int i = 0; i < _activeBuffers.Length; i++) EndRow(i, finalized);
        ForgetWay();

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
        _activeAlong = Array.Empty<List<double>>();
        ForgetWay();
    }

    private TrackModel? TryFinalizeBuffer(List<Vec3> raw, int rowIndexInPass)
    {
        if (raw.Count < 2)
            return null;

        double length = PolylineLength(raw);
        if (length < MinRowLengthMeters)
            return null;

        var simplified = SimplifyDouglasPeucker(CurveProcessing.SmoothAsDriven(raw, SmoothOverM), SimplifyToleranceMeters);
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
