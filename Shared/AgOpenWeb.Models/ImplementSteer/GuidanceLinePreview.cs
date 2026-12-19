// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Track;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Reference geometry sampled at a specific arc-length station along a guidance line or curve.
/// </summary>
public readonly record struct LinePreviewSample(
    double StationM,
    double Easting,
    double Northing,
    double HeadingRad,
    double CurvatureInvM,
    bool IsPastOpenEnd = false)
{
    public double HeadingDeg => HeadingRad * (180.0 / Math.PI);
}

/// <summary>
/// Result of projecting a world coordinate (Easting, Northing) onto a guidance path.
/// SignedCrossTrackM is positive to the right of the active travel direction and negative to the left.
/// </summary>
public readonly record struct PathProjectionResult(
    double StationM,
    double ClosestEasting,
    double ClosestNorthing,
    double PathHeadingRad,
    double CurvatureInvM,
    double SignedCrossTrackM,
    int SegmentIndex,
    bool IsPastOpenEnd)
{
    public double PathHeadingDeg => PathHeadingRad * (180.0 / Math.PI);
}

/// <summary>
/// Zero-allocation arc-length guidance path and curvature previewer supporting both infinite
/// straight AB lines and multi-point open or closed curves with smooth cubic Hermite arc fidelity.
/// </summary>
public sealed class GuidanceLinePreview
{
    private const double TwoPi = 2.0 * Math.PI;

    private readonly bool _isInfiniteLine;
    private readonly bool _isClosed;
    private readonly double _originE;
    private readonly double _originN;
    private readonly double _baseLineHeadingRad;

    // Curve vertex tables (empty for infinite AB lines)
    private readonly double[] _vertE;
    private readonly double[] _vertN;
    private readonly double[] _vertStationM;
    private readonly double[] _vertHeadingRad;
    private readonly double[] _vertCurvatureInvM;
    private readonly double[] _segLengthM;
    private readonly int _pointCount;
    private readonly int _segmentCount;
    private readonly double _totalLengthM;

    private bool _travelForward = true;
    private bool _directionLocked;

    private GuidanceLinePreview(double originE, double originN, double headingRad)
    {
        _isInfiniteLine = true;
        _isClosed = false;
        _originE = originE;
        _originN = originN;
        _baseLineHeadingRad = ImplementJointGeometry.NormalizeAngle(headingRad);

        _vertE = Array.Empty<double>();
        _vertN = Array.Empty<double>();
        _vertStationM = Array.Empty<double>();
        _vertHeadingRad = Array.Empty<double>();
        _vertCurvatureInvM = Array.Empty<double>();
        _segLengthM = Array.Empty<double>();
        _pointCount = 2;
        _segmentCount = 1;
        _totalLengthM = double.PositiveInfinity;
    }

    private GuidanceLinePreview(IReadOnlyList<Vec3> rawPoints, bool isClosed)
    {
        _isInfiniteLine = false;

        // Filter duplicate adjacent points (< 1 cm) to avoid degenerate segments
        var filtered = new List<(double E, double N)>(rawPoints.Count);
        for (int i = 0; i < rawPoints.Count; i++)
        {
            double e = rawPoints[i].Easting;
            double n = rawPoints[i].Northing;
            if (filtered.Count == 0)
            {
                filtered.Add((e, n));
                continue;
            }

            var prev = filtered[^1];
            double de = e - prev.E;
            double dn = n - prev.N;
            if (de * de + dn * dn >= 1e-4)
            {
                filtered.Add((e, n));
            }
        }

        if (isClosed && filtered.Count >= 3)
        {
            var first = filtered[0];
            var last = filtered[^1];
            double de = first.E - last.E;
            double dn = first.N - last.N;
            if (de * de + dn * dn < 1e-4)
            {
                filtered.RemoveAt(filtered.Count - 1);
            }
        }

        if (filtered.Count < 2)
        {
            throw new ArgumentException("Guidance path requires at least 2 distinct points.", nameof(rawPoints));
        }

        _isClosed = isClosed && filtered.Count >= 3;
        _pointCount = filtered.Count;
        _segmentCount = _isClosed ? _pointCount : _pointCount - 1;

        _vertE = new double[_pointCount];
        _vertN = new double[_pointCount];
        _vertStationM = new double[_pointCount];
        _vertHeadingRad = new double[_pointCount];
        _vertCurvatureInvM = new double[_pointCount];
        _segLengthM = new double[_segmentCount];

        for (int i = 0; i < _pointCount; i++)
        {
            _vertE[i] = filtered[i].E;
            _vertN[i] = filtered[i].N;
        }

        double cumDist = 0.0;
        for (int i = 0; i < _segmentCount; i++)
        {
            if (i < _pointCount)
            {
                _vertStationM[i] = cumDist;
            }

            int next = (i + 1) % _pointCount;
            double de = _vertE[next] - _vertE[i];
            double dn = _vertN[next] - _vertN[i];
            double len = Math.Sqrt(de * de + dn * dn);
            _segLengthM[i] = Math.Max(1e-6, len);
            cumDist += _segLengthM[i];
        }

        if (!_isClosed)
        {
            _vertStationM[_pointCount - 1] = cumDist;
        }

        _totalLengthM = cumDist;
        _originE = _vertE[0];
        _originN = _vertN[0];

        ComputeSmoothTangentsAndCurvatures();
        _baseLineHeadingRad = _vertHeadingRad[0];
    }

    public bool IsInfiniteLine => _isInfiniteLine;
    public bool IsClosed => _isClosed;
    public int PointCount => _pointCount;
    public int SegmentCount => _segmentCount;
    public double TotalLengthM => _totalLengthM;
    public bool IsTravelingForward => _travelForward;
    public bool IsDirectionLocked => _directionLocked;

    /// <summary>
    /// Creates an infinite straight AB guidance line from an anchor point and heading in radians clockwise from North.
    /// </summary>
    public static GuidanceLinePreview FromABLine(double originEasting, double originNorthing, double headingRad)
    {
        return new GuidanceLinePreview(originEasting, originNorthing, headingRad);
    }

    /// <summary>
    /// Creates an infinite straight AB guidance line passing from point A to point B.
    /// </summary>
    public static GuidanceLinePreview FromABPoints(double eastA, double northA, double eastB, double northB)
    {
        double de = eastB - eastA;
        double dn = northB - northA;
        if (de * de + dn * dn < 1e-8)
        {
            throw new ArgumentException("AB line points A and B cannot be identical.");
        }

        double heading = ImplementJointGeometry.NormalizeAngle(Math.Atan2(de, dn));
        return new GuidanceLinePreview(eastA, northA, heading);
    }

    /// <summary>
    /// Creates a multi-point curved guidance path from ordered world points.
    /// </summary>
    public static GuidanceLinePreview FromCurve(IReadOnlyList<Vec3> points, bool isClosed = false)
    {
        ArgumentNullException.ThrowIfNull(points);
        return new GuidanceLinePreview(points, isClosed);
    }

    /// <summary>
    /// Creates a <see cref="GuidanceLinePreview"/> from an AgOpenWeb <see cref="Track.Track"/>.
    /// </summary>
    public static GuidanceLinePreview FromTrack(Track.Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (track.Points is null || track.Points.Count < 2)
        {
            throw new ArgumentException("Track must contain at least 2 points.", nameof(track));
        }

        if (track.IsABLine)
        {
            var a = track.Points[0];
            var b = track.Points[1];
            double de = b.Easting - a.Easting;
            double dn = b.Northing - a.Northing;
            double h = (de * de + dn * dn > 1e-8) ? Math.Atan2(de, dn) : a.Heading;
            return FromABLine(a.Easting, a.Northing, h);
        }

        return FromCurve(track.Points, track.IsClosed);
    }

    /// <summary>
    /// Resets travel direction locking so the next acquisition determines forward vs reverse direction along the track.
    /// </summary>
    public void UnlockTravelDirection()
    {
        _directionLocked = false;
    }

    /// <summary>
    /// Explicitly sets and locks the travel direction along the path (true = A to B / increasing station; false = B to A).
    /// </summary>
    public void SetTravelDirection(bool forward, bool lockDirection = true)
    {
        _travelForward = forward;
        _directionLocked = lockDirection;
    }

    /// <summary>
    /// Resolves and locks travel direction relative to the vehicle's current heading if not already locked.
    /// </summary>
    public bool AcquireDirectionFromHeading(double easting, double northing, double vehicleHeadingRad, bool lockDirection = true)
    {
        if (_directionLocked)
        {
            return _travelForward;
        }

        double refForwardHeading;
        if (_isInfiniteLine)
        {
            refForwardHeading = _baseLineHeadingRad;
        }
        else
        {
            int seg = FindNearestSegmentGlobal(easting, northing);
            ProjectOntoSegmentHermite(seg, easting, northing, out double t, out _, out _, out double segHeading, out _);
            _ = t;
            refForwardHeading = segHeading;
        }

        double diff = ImplementJointGeometry.WrapPi(vehicleHeadingRad - refForwardHeading);
        _travelForward = Math.Abs(diff) <= (Math.PI * 0.5);
        _directionLocked = lockDirection;
        return _travelForward;
    }

    /// <summary>
    /// Projects a world coordinate (Easting, Northing) onto the path and returns signed cross-track error,
    /// tangent heading, curvature, and travel-oriented station.
    /// </summary>
    /// <param name="easting">Query Easting in meters.</param>
    /// <param name="northing">Query Northing in meters.</param>
    /// <param name="hintSegmentIndex">Optional segment index hint from previous step for O(1) local search (-1 = global search).</param>
    /// <param name="localWindowSegments">Half-window of segments searched around <paramref name="hintSegmentIndex"/>.</param>
    public PathProjectionResult Project(
        double easting,
        double northing,
        int hintSegmentIndex = -1,
        int localWindowSegments = 6)
    {
        if (_isInfiniteLine)
        {
            double dirHeading = _travelForward
                ? _baseLineHeadingRad
                : ImplementJointGeometry.NormalizeAngle(_baseLineHeadingRad + Math.PI);

            double sinH = Math.Sin(dirHeading);
            double cosH = Math.Cos(dirHeading);
            double de = easting - _originE;
            double dn = northing - _originN;

            double station = de * sinH + dn * cosH;
            double closestE = _originE + station * sinH;
            double closestN = _originN + station * cosH;
            double signedCrossTrack = de * cosH - dn * sinH;

            return new PathProjectionResult(
                station,
                closestE,
                closestN,
                dirHeading,
                CurvatureInvM: 0.0,
                signedCrossTrack,
                SegmentIndex: 0,
                IsPastOpenEnd: false);
        }

        int bestSeg;
        if (hintSegmentIndex < 0 || hintSegmentIndex >= _segmentCount)
        {
            bestSeg = FindNearestSegmentGlobal(easting, northing);
        }
        else
        {
            bestSeg = FindNearestSegmentLocal(easting, northing, hintSegmentIndex, localWindowSegments);
        }

        return FinalizeCurveProjection(bestSeg, easting, northing);
    }

    /// <summary>
    /// Projects a world coordinate onto the path while preferring segments whose travel-oriented
    /// heading is within <paramref name="maxHeadingDiffRad"/> of <paramref name="referenceHeadingRad"/>.
    /// Prevents initial snapping onto an opposite-heading exit leg on tight Omega, Keyhole, or S-turns.
    /// Zero heap allocations.
    /// </summary>
    public PathProjectionResult ProjectHeadingAware(
        double easting,
        double northing,
        double referenceHeadingRad,
        double maxHeadingDiffRad = 1.35)
    {
        if (_isInfiniteLine)
        {
            return Project(easting, northing);
        }

        int bestSeg = FindNearestSegmentHeadingAware(easting, northing, referenceHeadingRad, maxHeadingDiffRad);
        return FinalizeCurveProjection(bestSeg, easting, northing);
    }

    /// <summary>
    /// Projects a world coordinate within a restricted monotonic window around
    /// <paramref name="hintSegmentIndex"/> so close or self-crossing U-turn/S-turn legs never
    /// snap backward or across onto the opposite leg. Zero heap allocations.
    /// </summary>
    public PathProjectionResult ProjectMonotonic(
        double easting,
        double northing,
        int hintSegmentIndex,
        int backWindowSegments = 2,
        int forwardWindowSegments = 14,
        double? referenceHeadingRad = null,
        double maxHeadingDiffRad = 1.65)
    {
        if (_isInfiniteLine)
        {
            return Project(easting, northing);
        }

        if (hintSegmentIndex < 0 || hintSegmentIndex >= _segmentCount)
        {
            return referenceHeadingRad.HasValue
                ? ProjectHeadingAware(easting, northing, referenceHeadingRad.Value, maxHeadingDiffRad)
                : Project(easting, northing);
        }

        int back = Math.Max(0, backWindowSegments);
        int fwd = Math.Max(0, forwardWindowSegments);
        double bestDistSq = double.MaxValue;
        double bestHeadingDistSq = double.MaxValue;
        int bestSeg = hintSegmentIndex;
        int bestHeadingSeg = -1;

        for (int offset = -back; offset <= fwd; offset++)
        {
            int seg = hintSegmentIndex + offset;
            if (_isClosed)
            {
                seg = ((seg % _segmentCount) + _segmentCount) % _segmentCount;
            }
            else if (seg < 0 || seg >= _segmentCount)
            {
                continue;
            }

            double dSq = ChordDistanceSquared(seg, easting, northing);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestSeg = seg;
            }

            if (referenceHeadingRad.HasValue)
            {
                double segHeading = TravelChordHeading(seg);
                double diff = Math.Abs(ImplementJointGeometry.WrapPi(segHeading - referenceHeadingRad.Value));
                if (diff <= maxHeadingDiffRad && dSq < bestHeadingDistSq)
                {
                    bestHeadingDistSq = dSq;
                    bestHeadingSeg = seg;
                }
            }
        }

        int chosen = bestHeadingSeg >= 0 ? bestHeadingSeg : bestSeg;
        return FinalizeCurveProjection(chosen, easting, northing);
    }

    /// <summary>
    /// Returns the cumulative arc-length station (m) at the start of <paramref name="segmentIndex"/>.
    /// </summary>
    public double GetSegmentStartStationM(int segmentIndex)
    {
        if (_isInfiniteLine || _segmentCount == 0)
        {
            return 0.0;
        }

        return _vertStationM[Math.Clamp(segmentIndex, 0, _segmentCount - 1)];
    }

    /// <summary>
    /// Projects a world coordinate within a distance-bounded monotonic window around
    /// <paramref name="hintSegmentIndex"/> so dense or coarse recorded paths, loops with coincident
    /// start/end, and self-crossing routes never snap onto the wrong branch. Zero heap allocations.
    /// </summary>
    public PathProjectionResult ProjectMonotonicByDistance(
        double easting,
        double northing,
        int hintSegmentIndex,
        double backMeters = 2.5,
        double forwardMeters = 12.0,
        double? referenceHeadingRad = null,
        double maxHeadingDiffRad = 1.65)
    {
        if (_isInfiniteLine)
        {
            return Project(easting, northing);
        }

        if (hintSegmentIndex < 0 || hintSegmentIndex >= _segmentCount)
        {
            return referenceHeadingRad.HasValue
                ? ProjectHeadingAware(easting, northing, referenceHeadingRad.Value, maxHeadingDiffRad)
                : Project(easting, northing);
        }

        double targetBack = Math.Max(0.5, backMeters);
        double targetFwd = Math.Max(1.0, forwardMeters);

        int backSegs = 0;
        double accumBack = 0.0;
        while (backSegs < 64 && (backSegs < 2 || accumBack < targetBack))
        {
            int nextSeg = hintSegmentIndex - (backSegs + 1);
            if (!_isClosed && nextSeg < 0)
            {
                break;
            }

            if (_isClosed)
            {
                nextSeg = ((nextSeg % _segmentCount) + _segmentCount) % _segmentCount;
            }

            backSegs++;
            accumBack += _segLengthM[nextSeg];
        }

        int fwdSegs = 0;
        double accumFwd = 0.0;
        while (fwdSegs < 128 && (fwdSegs < 12 || accumFwd < targetFwd))
        {
            int nextSeg = hintSegmentIndex + (fwdSegs + 1);
            if (!_isClosed && nextSeg >= _segmentCount)
            {
                break;
            }

            if (_isClosed)
            {
                nextSeg = ((nextSeg % _segmentCount) + _segmentCount) % _segmentCount;
            }

            fwdSegs++;
            accumFwd += _segLengthM[nextSeg];
        }

        return ProjectMonotonic(
            easting,
            northing,
            hintSegmentIndex,
            backSegs,
            fwdSegs,
            referenceHeadingRad,
            maxHeadingDiffRad);
    }

    private PathProjectionResult FinalizeCurveProjection(int bestSeg, double easting, double northing)
    {
        // Check open curve extension beyond start or end
        if (!_isClosed)
        {
            if (bestSeg == 0)
            {
                double sin0 = Math.Sin(_vertHeadingRad[0]);
                double cos0 = Math.Cos(_vertHeadingRad[0]);
                double along0 = (easting - _vertE[0]) * sin0 + (northing - _vertN[0]) * cos0;
                if (along0 < 0.0)
                {
                    double closestE = _vertE[0] + along0 * sin0;
                    double closestN = _vertN[0] + along0 * cos0;
                    return BuildCurveProjection(
                        easting, northing,
                        rawStationM: along0,
                        closestE, closestN,
                        rawHeadingRad: _vertHeadingRad[0],
                        rawCurvatureInvM: 0.0,
                        segmentIndex: 0,
                        pastStart: true,
                        pastEnd: false);
                }
            }

            if (bestSeg == _segmentCount - 1)
            {
                int endIdx = _pointCount - 1;
                double sinEnd = Math.Sin(_vertHeadingRad[endIdx]);
                double cosEnd = Math.Cos(_vertHeadingRad[endIdx]);
                double alongEnd = (easting - _vertE[endIdx]) * sinEnd + (northing - _vertN[endIdx]) * cosEnd;
                if (alongEnd > 0.0)
                {
                    double closestE = _vertE[endIdx] + alongEnd * sinEnd;
                    double closestN = _vertN[endIdx] + alongEnd * cosEnd;
                    return BuildCurveProjection(
                        easting, northing,
                        rawStationM: _totalLengthM + alongEnd,
                        closestE, closestN,
                        rawHeadingRad: _vertHeadingRad[endIdx],
                        rawCurvatureInvM: 0.0,
                        segmentIndex: bestSeg,
                        pastStart: false,
                        pastEnd: true);
                }
            }
        }

        ProjectOntoSegmentHermite(
            bestSeg,
            easting,
            northing,
            out double tSeg,
            out double cE,
            out double cN,
            out double rawHeading,
            out double rawKappa);

        double rawStation = _vertStationM[bestSeg] + tSeg * _segLengthM[bestSeg];
        bool nearEnd = !_isClosed && (_travelForward
            ? (_totalLengthM - rawStation) <= 0.50
            : rawStation <= 0.50);

        return BuildCurveProjection(
            easting,
            northing,
            rawStation,
            cE,
            cN,
            rawHeading,
            rawKappa,
            bestSeg,
            pastStart: false,
            pastEnd: nearEnd && _travelForward,
            forceAtEnd: nearEnd);
    }

    /// <summary>
    /// Samples the guidance reference path at a travel-oriented station (as returned by <see cref="Project"/>
    /// plus any forward lookahead distance <c>deltaS &gt;= 0</c>).
    /// </summary>
    public LinePreviewSample SampleAtTravelStation(double travelStationM, int hintSegmentIndex = -1)
    {
        if (_isInfiniteLine)
        {
            double dirHeading = _travelForward
                ? _baseLineHeadingRad
                : ImplementJointGeometry.NormalizeAngle(_baseLineHeadingRad + Math.PI);
            double sinH = Math.Sin(dirHeading);
            double cosH = Math.Cos(dirHeading);
            return new LinePreviewSample(
                travelStationM,
                _originE + travelStationM * sinH,
                _originN + travelStationM * cosH,
                dirHeading,
                CurvatureInvM: 0.0,
                IsPastOpenEnd: false);
        }

        double rawS = _travelForward ? travelStationM : (_totalLengthM - travelStationM);

        if (_isClosed)
        {
            rawS %= _totalLengthM;
            if (rawS < 0.0) rawS += _totalLengthM;
        }
        else
        {
            if (rawS <= 0.0)
            {
                double sin0 = Math.Sin(_vertHeadingRad[0]);
                double cos0 = Math.Cos(_vertHeadingRad[0]);
                double e0 = _vertE[0] + rawS * sin0;
                double n0 = _vertN[0] + rawS * cos0;
                double h0 = _travelForward
                    ? _vertHeadingRad[0]
                    : ImplementJointGeometry.NormalizeAngle(_vertHeadingRad[0] + Math.PI);
                return new LinePreviewSample(
                    travelStationM,
                    e0,
                    n0,
                    h0,
                    CurvatureInvM: 0.0,
                    IsPastOpenEnd: !_travelForward && rawS <= 0.50);
            }

            if (rawS >= _totalLengthM)
            {
                int endIdx = _pointCount - 1;
                double over = rawS - _totalLengthM;
                double sinE = Math.Sin(_vertHeadingRad[endIdx]);
                double cosE = Math.Cos(_vertHeadingRad[endIdx]);
                double eEnd = _vertE[endIdx] + over * sinE;
                double nEnd = _vertN[endIdx] + over * cosE;
                double hEnd = _travelForward
                    ? _vertHeadingRad[endIdx]
                    : ImplementJointGeometry.NormalizeAngle(_vertHeadingRad[endIdx] + Math.PI);
                return new LinePreviewSample(
                    travelStationM,
                    eEnd,
                    nEnd,
                    hEnd,
                    CurvatureInvM: 0.0,
                    IsPastOpenEnd: _travelForward);
            }
        }

        int segIdx = LocateSegmentByRawStation(rawS, hintSegmentIndex);
        double t = Math.Clamp((rawS - _vertStationM[segIdx]) / _segLengthM[segIdx], 0.0, 1.0);
        EvaluateHermite(segIdx, t, out double sampleE, out double sampleN, out double rawHeading, out double rawKappa);

        double outHeading = _travelForward
            ? rawHeading
            : ImplementJointGeometry.NormalizeAngle(rawHeading + Math.PI);
        double outKappa = _travelForward ? rawKappa : -rawKappa;
        bool isPast = !_isClosed && (_travelForward
            ? (_totalLengthM - rawS) <= 0.50
            : rawS <= 0.50);

        return new LinePreviewSample(travelStationM, sampleE, sampleN, outHeading, outKappa, isPast);
    }

    /// <summary>
    /// Fills a caller-supplied span with evenly spaced path and curvature preview samples starting at
    /// <paramref name="currentTravelStationM"/> up to <c>horizonSteps * stepDistanceM</c> ahead.
    /// Zero heap allocations.
    /// </summary>
    public void SampleHorizonAhead(
        double currentTravelStationM,
        double stepDistanceM,
        Span<LinePreviewSample> destination,
        int hintSegmentIndex = -1)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            double s = currentTravelStationM + (i + 1) * stepDistanceM;
            destination[i] = SampleAtTravelStation(s, hintSegmentIndex);
        }
    }

    private PathProjectionResult BuildCurveProjection(
        double queryE,
        double queryN,
        double rawStationM,
        double closestE,
        double closestN,
        double rawHeadingRad,
        double rawCurvatureInvM,
        int segmentIndex,
        bool pastStart,
        bool pastEnd,
        bool forceAtEnd = false)
    {
        double travelHeading = _travelForward
            ? rawHeadingRad
            : ImplementJointGeometry.NormalizeAngle(rawHeadingRad + Math.PI);
        double travelKappa = _travelForward ? rawCurvatureInvM : -rawCurvatureInvM;
        double travelStation = _travelForward ? rawStationM : (_totalLengthM - rawStationM);

        double sinH = Math.Sin(travelHeading);
        double cosH = Math.Cos(travelHeading);
        double signedCrossTrack = (queryE - closestE) * cosH - (queryN - closestN) * sinH;

        bool pastTravelEnd = forceAtEnd || (_travelForward ? pastEnd : pastStart);
        return new PathProjectionResult(
            travelStation,
            closestE,
            closestN,
            travelHeading,
            travelKappa,
            signedCrossTrack,
            segmentIndex,
            pastTravelEnd);
    }

    private void ComputeSmoothTangentsAndCurvatures()
    {
        if (_pointCount == 2 && !_isClosed)
        {
            double h = ImplementJointGeometry.NormalizeAngle(
                Math.Atan2(_vertE[1] - _vertE[0], _vertN[1] - _vertN[0]));
            _vertHeadingRad[0] = h;
            _vertHeadingRad[1] = h;
            _vertCurvatureInvM[0] = 0.0;
            _vertCurvatureInvM[1] = 0.0;
            return;
        }

        for (int i = 0; i < _pointCount; i++)
        {
            bool isStart = !_isClosed && i == 0;
            bool isEnd = !_isClosed && i == _pointCount - 1;

            if (!isStart && !isEnd)
            {
                int prev = (i - 1 + _pointCount) % _pointCount;
                int next = (i + 1) % _pointCount;
                ComputeThreePointCircle(
                    _vertE[prev], _vertN[prev],
                    _vertE[i], _vertN[i],
                    _vertE[next], _vertN[next],
                    out double tangentRad,
                    out double kappa);

                _vertHeadingRad[i] = tangentRad;
                _vertCurvatureInvM[i] = kappa;
            }
        }

        if (!_isClosed)
        {
            // Extrapolate endpoint tangents cleanly from adjacent interior vertex curvature
            // so circular arcs and straight lines both have exact endpoint tangents
            double chord0 = Math.Atan2(_vertE[1] - _vertE[0], _vertN[1] - _vertN[0]);
            double delta1 = ImplementJointGeometry.WrapPi(_vertHeadingRad[1] - chord0);
            _vertHeadingRad[0] = ImplementJointGeometry.NormalizeAngle(chord0 - delta1);
            _vertCurvatureInvM[0] = _vertCurvatureInvM[1];

            int last = _pointCount - 1;
            double chordLast = Math.Atan2(_vertE[last] - _vertE[last - 1], _vertN[last] - _vertN[last - 1]);
            double deltaPrev = ImplementJointGeometry.WrapPi(chordLast - _vertHeadingRad[last - 1]);
            _vertHeadingRad[last] = ImplementJointGeometry.NormalizeAngle(chordLast + deltaPrev);
            _vertCurvatureInvM[last] = _vertCurvatureInvM[last - 1];
        }
    }

    private static void ComputeThreePointCircle(
        double e0, double n0,
        double e1, double n1,
        double e2, double n2,
        out double tangentHeadingRad,
        out double curvatureInvM)
    {
        double uE = e1 - e0;
        double uN = n1 - n0;
        double vE = e2 - e1;
        double vN = n2 - n1;
        double wE = e2 - e0;
        double wN = n2 - n0;

        double d1 = Math.Sqrt(uE * uE + uN * uN);
        double d2 = Math.Sqrt(vE * vE + vN * vN);
        double d3 = Math.Sqrt(wE * wE + wN * wN);

        if (d1 < 1e-6 || d2 < 1e-6 || d3 < 1e-6)
        {
            tangentHeadingRad = ImplementJointGeometry.NormalizeAngle(Math.Atan2(wE, wN));
            curvatureInvM = 0.0;
            return;
        }

        // Clockwise signed cross product in (Easting, Northing): + for right/clockwise turn
        double crossCw = vE * uN - vN * uE;
        double kappa = (2.0 * crossCw) / (d1 * d2 * d3);
        curvatureInvM = Math.Clamp(kappa, -0.5, 0.5);

        double chord1Heading = Math.Atan2(uE, uN);
        double halfTurn1 = Math.Asin(Math.Clamp(0.5 * curvatureInvM * d1, -1.0, 1.0));
        tangentHeadingRad = ImplementJointGeometry.NormalizeAngle(chord1Heading + halfTurn1);
    }

    private int FindNearestSegmentGlobal(double e, double n)
    {
        double bestDistSq = double.MaxValue;
        int bestSeg = 0;

        for (int i = 0; i < _segmentCount; i++)
        {
            double dSq = ChordDistanceSquared(i, e, n);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestSeg = i;
            }
        }

        return bestSeg;
    }

    private int FindNearestSegmentHeadingAware(double e, double n, double referenceHeadingRad, double maxHeadingDiffRad)
    {
        double bestDistSq = double.MaxValue;
        double bestHeadingDistSq = double.MaxValue;
        int bestSeg = 0;
        int bestHeadingSeg = -1;

        for (int i = 0; i < _segmentCount; i++)
        {
            double dSq = ChordDistanceSquared(i, e, n);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestSeg = i;
            }

            double segHeading = TravelChordHeading(i);
            double diff = Math.Abs(ImplementJointGeometry.WrapPi(segHeading - referenceHeadingRad));
            if (diff <= maxHeadingDiffRad && dSq < bestHeadingDistSq)
            {
                bestHeadingDistSq = dSq;
                bestHeadingSeg = i;
            }
        }

        return bestHeadingSeg >= 0 ? bestHeadingSeg : bestSeg;
    }

    private double TravelChordHeading(int segIdx)
    {
        int next = (segIdx + 1) % _pointCount;
        double dx = _vertE[next] - _vertE[segIdx];
        double dy = _vertN[next] - _vertN[segIdx];
        double h = (dx * dx + dy * dy > 1e-10) ? Math.Atan2(dx, dy) : _vertHeadingRad[segIdx];
        return _travelForward
            ? ImplementJointGeometry.NormalizeAngle(h)
            : ImplementJointGeometry.NormalizeAngle(h + Math.PI);
    }

    private int FindNearestSegmentLocal(double e, double n, int centerSeg, int window)
    {
        double bestDistSq = double.MaxValue;
        int bestSeg = centerSeg;

        for (int offset = -window; offset <= window; offset++)
        {
            int seg = centerSeg + offset;
            if (_isClosed)
            {
                seg = ((seg % _segmentCount) + _segmentCount) % _segmentCount;
            }
            else if (seg < 0 || seg >= _segmentCount)
            {
                continue;
            }

            double dSq = ChordDistanceSquared(seg, e, n);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestSeg = seg;
            }
        }

        return bestSeg;
    }

    private double ChordDistanceSquared(int segIdx, double e, double n)
    {
        int next = (segIdx + 1) % _pointCount;
        double aE = _vertE[segIdx];
        double aN = _vertN[segIdx];
        double dx = _vertE[next] - aE;
        double dy = _vertN[next] - aN;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-10)
        {
            double pe = e - aE;
            double pn = n - aN;
            return pe * pe + pn * pn;
        }

        double t = Math.Clamp(((e - aE) * dx + (n - aN) * dy) / lenSq, 0.0, 1.0);
        double cE = aE + t * dx;
        double cN = aN + t * dy;
        double de = e - cE;
        double dn = n - cN;
        return de * de + dn * dn;
    }

    private int LocateSegmentByRawStation(double rawS, int hintSegment)
    {
        if (hintSegment >= 0 && hintSegment < _segmentCount)
        {
            // Fast O(1) scan around hint
            int seg = hintSegment;
            for (int step = 0; step < 8; step++)
            {
                double s0 = _vertStationM[seg];
                double s1 = s0 + _segLengthM[seg];
                if (rawS >= s0 && rawS <= s1)
                {
                    return seg;
                }

                if (rawS > s1)
                {
                    if (seg + 1 < _segmentCount) seg++;
                    else break;
                }
                else
                {
                    if (seg > 0) seg--;
                    else break;
                }
            }
        }

        // Binary search fallback O(log N)
        int lo = 0;
        int hi = _segmentCount - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_vertStationM[mid] <= rawS)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    private void ProjectOntoSegmentHermite(
        int segIdx,
        double queryE,
        double queryN,
        out double tOut,
        out double closestE,
        out double closestN,
        out double headingRad,
        out double curvatureInvM)
    {
        int next = (segIdx + 1) % _pointCount;
        double aE = _vertE[segIdx];
        double aN = _vertN[segIdx];
        double dx = _vertE[next] - aE;
        double dy = _vertN[next] - aN;
        double lenSq = dx * dx + dy * dy;

        double t = lenSq > 1e-10
            ? Math.Clamp(((queryE - aE) * dx + (queryN - aN) * dy) / lenSq, 0.0, 1.0)
            : 0.0;

        // Two damped Gauss-Newton refinements on the cubic Hermite curve eliminate chord sagitta error
        for (int iter = 0; iter < 2; iter++)
        {
            EvaluateHermiteWithDerivative(
                segIdx, t,
                out double pE, out double pN,
                out double dEdt, out double dNdt,
                out _, out _);

            double denom = dEdt * dEdt + dNdt * dNdt;
            if (denom < 1e-10) break;

            double num = (queryE - pE) * dEdt + (queryN - pN) * dNdt;
            double dt = num / denom;
            t = Math.Clamp(t + dt, 0.0, 1.0);
            if (Math.Abs(dt) < 1e-5) break;
        }

        tOut = t;
        EvaluateHermite(segIdx, t, out closestE, out closestN, out headingRad, out curvatureInvM);
    }

    private void EvaluateHermite(
        int segIdx,
        double t,
        out double e,
        out double n,
        out double headingRad,
        out double curvatureInvM)
    {
        EvaluateHermiteWithDerivative(
            segIdx, t,
            out e, out n,
            out double dEdt, out double dNdt,
            out headingRad, out curvatureInvM);
        _ = dEdt;
        _ = dNdt;
    }

    private void EvaluateHermiteWithDerivative(
        int segIdx,
        double t,
        out double e,
        out double n,
        out double dEdt,
        out double dNdt,
        out double headingRad,
        out double curvatureInvM)
    {
        int next = (segIdx + 1) % _pointCount;
        double len = _segLengthM[segIdx];

        double p0E = _vertE[segIdx];
        double p0N = _vertN[segIdx];
        double p1E = _vertE[next];
        double p1N = _vertN[next];

        double m0E = len * Math.Sin(_vertHeadingRad[segIdx]);
        double m0N = len * Math.Cos(_vertHeadingRad[segIdx]);
        double m1E = len * Math.Sin(_vertHeadingRad[next]);
        double m1N = len * Math.Cos(_vertHeadingRad[next]);

        double t2 = t * t;
        double t3 = t2 * t;

        double h00 = 2.0 * t3 - 3.0 * t2 + 1.0;
        double h10 = t3 - 2.0 * t2 + t;
        double h01 = -2.0 * t3 + 3.0 * t2;
        double h11 = t3 - t2;

        e = h00 * p0E + h10 * m0E + h01 * p1E + h11 * m1E;
        n = h00 * p0N + h10 * m0N + h01 * p1N + h11 * m1N;

        double dh00 = 6.0 * t2 - 6.0 * t;
        double dh10 = 3.0 * t2 - 4.0 * t + 1.0;
        double dh01 = -6.0 * t2 + 6.0 * t;
        double dh11 = 3.0 * t2 - 2.0 * t;

        dEdt = dh00 * p0E + dh10 * m0E + dh01 * p1E + dh11 * m1E;
        dNdt = dh00 * p0N + dh10 * m0N + dh01 * p1N + dh11 * m1N;

        headingRad = ImplementJointGeometry.NormalizeAngle(Math.Atan2(dEdt, dNdt));
        curvatureInvM = _vertCurvatureInvM[segIdx] + t * (_vertCurvatureInvM[next] - _vertCurvatureInvM[segIdx]);
    }
}

/// <summary>
/// Resolves ground slope preview along the tractor's recorded wheel track ahead of trailing implements
/// for Phase 5 ("MPC on lines"), transforming slopes accurately across curved path heading changes
/// without requiring a 3D field elevation map (which is added in Phase 6).
/// </summary>
public static class TractorTrackSlopePreview
{
    /// <summary>
    /// Resolves world-frame terrain slope partial derivatives (dZ/dE, dZ/dN) at a predicted trailing axle
    /// position along the MPC horizon using the tractor's recorded wheel track memory when behind the
    /// tractor's current axle, and smoothly falling back to the tractor's live measured ground gradient
    /// once the predicted axle reaches or passes the tractor's current position.
    /// </summary>
    public static (double DzDe, double DzDn, bool UsedTrackMemory) ResolveWorldGradientAt(
        ITractorTrackMemory? trackMemory,
        double queryEasting,
        double queryNorthing,
        double queryHeadingRad,
        double currentTractorE,
        double currentTractorN,
        double currentTractorHeadingRad,
        double liveTractorDzDe,
        double liveTractorDzDn,
        double regionalMeanDzDe,
        double regionalMeanDzDn,
        double maxSearchRadiusM = 2.5,
        double maxTrailBufferM = 50.0)
    {
        double sinTh0 = Math.Sin(currentTractorHeadingRad);
        double cosTh0 = Math.Cos(currentTractorHeadingRad);
        double aheadOfTractorM = (queryEasting - currentTractorE) * sinTh0 +
                                 (queryNorthing - currentTractorN) * cosTh0;

        if (trackMemory is not null && trackMemory.Count > 0 && aheadOfTractorM <= 0.35)
        {
            if (trackMemory.TryQueryAt(
                    queryEasting,
                    queryNorthing,
                    queryHeadingRad,
                    maxSearchRadiusM,
                    out var match,
                    maxTrailDistanceM: maxTrailBufferM,
                    currentPassOnly: true))
            {
                var (trackDzDe, trackDzDn) = match.InterpolatedSlope.ToWorldGradient(queryHeadingRad);

                if (aheadOfTractorM > -0.20)
                {
                    double alpha = Math.Clamp((aheadOfTractorM + 0.20) / 0.55, 0.0, 1.0);
                    return (
                        trackDzDe * (1.0 - alpha) + liveTractorDzDe * alpha,
                        trackDzDn * (1.0 - alpha) + liveTractorDzDn * alpha,
                        true);
                }

                return (trackDzDe, trackDzDn, true);
            }
        }

        // Ahead of the tractor's current position (un-driven ground without a Phase 6 3D map):
        // decay localized berm/ridge deviations smoothly toward the recent regional slope over ~7 m
        if (aheadOfTractorM > 0.0)
        {
            double decay = Math.Exp(-aheadOfTractorM / 7.0);
            return (
                regionalMeanDzDe + (liveTractorDzDe - regionalMeanDzDe) * decay,
                regionalMeanDzDn + (liveTractorDzDn - regionalMeanDzDn) * decay,
                false);
        }

        return (liveTractorDzDe, liveTractorDzDn, false);
    }
}
