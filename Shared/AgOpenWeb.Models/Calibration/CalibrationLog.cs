// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace AgOpenWeb.Models.Calibration;

/// <summary>
/// The calibrations measured on the vehicle profile in use (<see cref="Configuration.ConfigurationStore.Calibrations"/>;
/// fork only): every step that measures adds what it measured here, and <c>CalibrationHistoryService</c> writes each
/// one to that vehicle's history file as it comes (<see cref="Recorded"/>) and puts the vehicle's history back here when
/// another vehicle profile is in use. A later feature reads the last one of a kind with <see cref="Latest"/>. What is
/// not on the disk yet is the history service's to keep (its <c>Unwritten</c>), not this list's: this holds data only.
/// <para>Thread: the host loop's, where the steer wizard, the line tune and the AutoSteer page run; nothing here
/// locks.</para>
/// </summary>
public sealed class CalibrationLog
{
    /// <summary>The records kept in memory (the newest); the history file keeps every one.</summary>
    public const int Kept = 500;

    private readonly List<CalibrationRecord> _records = new();
    private readonly Func<string> _vehicle;

    public CalibrationLog(Func<string> vehicle) => _vehicle = vehicle;

    /// <summary>The clock a record is stamped with; tests set it.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>The vehicle's records, oldest first.</summary>
    public IReadOnlyList<CalibrationRecord> Records => _records;

    /// <summary>A record was added (not when the history is put back): it is written to the history file.</summary>
    public event Action<CalibrationRecord>? Recorded;

    /// <summary>Keep <paramref name="record"/>, stamped with the time and the vehicle profile in use when it has none
    /// (a run that names the vehicle it started on keeps that one).</summary>
    public CalibrationRecord Add(CalibrationRecord record)
    {
        if (record.When == default)
            record.When = Clock();
        string current = _vehicle() ?? "";
        if (string.IsNullOrEmpty(record.Vehicle))
            record.Vehicle = current;
        // One measured on a vehicle profile that is no longer in use (a run that ended as another was loaded) goes to
        // that vehicle's file only.
        if (record.Vehicle == current)
            Keep(record);
        Recorded?.Invoke(record);
        return record;
    }

    /// <summary>The history of another vehicle profile (oldest first: its file's records, then those not on the disk
    /// yet), as the history service read it: nothing is written.</summary>
    public void Replace(IEnumerable<CalibrationRecord> records)
    {
        _records.Clear();
        foreach (var r in records)
            Keep(r);
    }

    /// <summary>The newest record of <paramref name="kind"/>, or of that kind with that outcome; null when there is none.</summary>
    public CalibrationRecord? Latest(string kind, string? outcome = null)
    {
        for (int i = _records.Count - 1; i >= 0; i--)
            if (_records[i].Kind == kind && (outcome == null || _records[i].Outcome == outcome))
                return _records[i];
        return null;
    }

    private void Keep(CalibrationRecord record)
    {
        _records.Add(record);
        if (_records.Count > Kept)
            _records.RemoveRange(0, _records.Count - Kept);
    }
}
