// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// A single point recorded along the tractor's driven track.
/// </summary>
public readonly record struct TrackHistoryPoint(
    double Easting,
    double Northing,
    double RollRad,
    double PitchRad,
    double ElevationM,
    long TimestampMs)
{
    public double RollDeg => RollRad * (180.0 / Math.PI);
    public double PitchDeg => PitchRad * (180.0 / Math.PI);
}

/// <summary>
/// Circular spatial buffer maintaining at least 50 m of the tractor's past track
/// at approximately 0.25 m spatial resolution, used to borrow tractor roll
/// at the spot currently occupied by an implement without its own roll sensor.
/// </summary>
public sealed class TractorTrackBuffer
{
    private readonly double _bufferDistanceM;
    private readonly double _sampleIntervalM;
    private readonly List<TrackHistoryPoint> _points;
    private double _totalDistanceM;
    private TrackHistoryPoint _lastPoint;
    private bool _hasPoint;

    public TractorTrackBuffer(double bufferDistanceM = 50.0, double sampleIntervalM = 0.25)
    {
        _bufferDistanceM = bufferDistanceM;
        _sampleIntervalM = sampleIntervalM;
        _points = new List<TrackHistoryPoint>(250);
    }

    public int Count => _points.Count;
    public IReadOnlyList<TrackHistoryPoint> Points => _points;

    public void Reset()
    {
        _points.Clear();
        _totalDistanceM = 0.0;
        _hasPoint = false;
    }

    /// <summary>
    /// Adds a new tractor position and attitude to the track buffer if it has moved at least sampleIntervalM.
    /// </summary>
    public void AddFix(double easting, double northing, double rollRad, double pitchRad, double elevationM, long timestampMs)
    {
        var newPoint = new TrackHistoryPoint(easting, northing, rollRad, pitchRad, elevationM, timestampMs);

        if (!_hasPoint)
        {
            _points.Add(newPoint);
            _lastPoint = newPoint;
            _hasPoint = true;
            return;
        }

        double de = easting - _lastPoint.Easting;
        double dn = northing - _lastPoint.Northing;
        double distSq = de * de + dn * dn;

        if (distSq >= _sampleIntervalM * _sampleIntervalM)
        {
            double dist = Math.Sqrt(distSq);
            _totalDistanceM += dist;
            _points.Add(newPoint);
            _lastPoint = newPoint;

            // Prune points older than bufferDistanceM
            PruneBuffer();
        }
    }

    /// <summary>
    /// Finds the nearest track point to the given position and returns its roll, pitch, and elevation.
    /// </summary>
    public bool TryGetNearestPoint(
        double easting,
        double northing,
        out TrackHistoryPoint nearest,
        out double distanceM)
    {
        if (_points.Count == 0)
        {
            nearest = default;
            distanceM = double.MaxValue;
            return false;
        }

        double minSq = double.MaxValue;
        int bestIdx = -1;

        // Search backward from most recent points
        for (int i = _points.Count - 1; i >= 0; i--)
        {
            var p = _points[i];
            double de = p.Easting - easting;
            double dn = p.Northing - northing;
            double dSq = de * de + dn * dn;

            if (dSq < minSq)
            {
                minSq = dSq;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0)
        {
            nearest = _points[bestIdx];
            distanceM = Math.Sqrt(minSq);
            return true;
        }

        nearest = default;
        distanceM = double.MaxValue;
        return false;
    }

    private void PruneBuffer()
    {
        // Keep points spanning approximately _bufferDistanceM
        while (_points.Count > 2)
        {
            // Compute cumulative distance from end to start
            double currentSpan = 0.0;
            int pruneBefore = 0;
            for (int i = _points.Count - 1; i > 0; i--)
            {
                double de = _points[i].Easting - _points[i - 1].Easting;
                double dn = _points[i].Northing - _points[i - 1].Northing;
                currentSpan += Math.Sqrt(de * de + dn * dn);
                if (currentSpan > _bufferDistanceM + 1.0) // small margin past buffer distance
                {
                    pruneBefore = i - 1;
                    break;
                }
            }

            if (pruneBefore > 0)
            {
                _points.RemoveRange(0, pruneBefore);
            }
            break;
        }
    }
}
