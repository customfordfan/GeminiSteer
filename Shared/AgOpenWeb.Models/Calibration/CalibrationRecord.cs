// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace AgOpenWeb.Models.Calibration;

/// <summary>The calibrations that keep what they measured (<see cref="CalibrationRecord.Kind"/>), and their names in words.</summary>
public static class CalibrationKinds
{
    public const string RollZero = "rollZero";
    public const string WasZero = "wasZero";
    public const string MotorTest = "motorTest";
    public const string MaxSteeringAngle = "maxSteeringAngle";
    public const string CpdCircle = "cpdCircle";
    public const string AckermannCircle = "ackermannCircle";
    public const string TuneSteering = "tuneSteering";
    public const string SmartWas = "smartWas";
    public const string LineTune = "lineTune";
    /// <summary>A trailed implement's roll zero, measured standing one way and turned round (fork only).</summary>
    public const string ImplementRollZero = "implementRollZero";
    /// <summary>The tractor's roll zero, measured standing one way and turned round with the rear wheels on the same marks
    /// (the steer wizard's Roll step, or the Tractor Roll Zero card opened from Roll Correction or Vehicle › Roll; its
    /// value <c>onTheCard</c> says which: true the card, false the wizard; fork only).</summary>
    public const string RollZeroTurned = "rollZeroTurned";

    /// <summary>The calibration's name as the operator knows it (the step's or the panel's title).</summary>
    public static string Title(string kind) => kind switch
    {
        RollZero => "Roll zero",
        WasZero => "WAS zero",
        MotorTest => "Motor test",
        MaxSteeringAngle => "Maximum Steering Angle",
        CpdCircle => "CPD circle",
        AckermannCircle => "Ackermann circle",
        TuneSteering => "Tune the Wheel Response",
        SmartWas => "Smart WAS",
        LineTune => "Tune on Line",
        ImplementRollZero => "Implement roll zero (turned round)",
        RollZeroTurned => "Roll zero (turned round)",
        _ => kind,
    };
}

/// <summary>What became of a calibration's result (<see cref="CalibrationRecord.Outcome"/>).</summary>
public static class CalibrationOutcomes
{
    /// <summary>The setting was changed from it.</summary>
    public const string Set = "set";
    /// <summary>It ran to an end, but the setting was left as it was (the step's reason is the summary): what it measured
    /// is in its values, none when it was refused before it measured anything (a run that can't start, a first sample
    /// refused).</summary>
    public const string NotSet = "not set";
    /// <summary>Values found, waiting for the operator to take them or not.</summary>
    public const string Found = "found";
    /// <summary>The operator took the values found.</summary>
    public const string Taken = "taken";
    /// <summary>The operator kept the old values.</summary>
    public const string KeptOld = "kept old";
    /// <summary>The run stopped before its end: what it had measured by then.</summary>
    public const string Stopped = "stopped";
}

/// <summary>A table of measurements: one row per level tried (a PWM, a gain, a value), its numbers in the columns' order.</summary>
public sealed class CalibrationTable
{
    public List<string> Columns { get; set; } = new();
    public List<double[]> Rows { get; set; } = new();
}

/// <summary>
/// What one calibration measured, when, on which vehicle profile, and what became of it: every reading it took, the
/// setting it gave and the setting before, whether the setting was changed from it or not. Renato's rule (30 Nov 2026):
/// keep every value a calibration measures, even one nothing reads yet; a value thrown away has to be measured again on
/// the tractor when a later feature needs it (the wheel speed of Tune steering was in old logs only). Kept one record a
/// line in the vehicle's history (<c>CalibrationHistoryService</c>) and in every bug report. Fork only.
/// <para>The numbers are in <see cref="Values"/> (one name each, units in the name: <c>rightDeg</c>, <c>diameterM</c>,
/// <c>speedKmh</c>) and <see cref="Tables"/>; <see cref="Notes"/> are the step's own lines in words.</para>
/// </summary>
public sealed class CalibrationRecord
{
    public CalibrationRecord() { }

    public CalibrationRecord(string kind, string outcome, string summary)
    {
        Kind = kind;
        Outcome = outcome;
        Summary = summary;
    }

    /// <summary>When it was measured (UTC); set by <see cref="CalibrationLog.Add"/> when left out.</summary>
    public DateTimeOffset When { get; set; }

    /// <summary>The vehicle profile in use; set by <see cref="CalibrationLog.Add"/> when left out.</summary>
    public string Vehicle { get; set; } = "";

    /// <summary>Which calibration (<see cref="CalibrationKinds"/>).</summary>
    public string Kind { get; set; } = "";

    /// <summary>What became of it (<see cref="CalibrationOutcomes"/>).</summary>
    public string Outcome { get; set; } = "";

    /// <summary>One line in words: the result, or why the setting was not changed.</summary>
    public string Summary { get; set; } = "";

    public Dictionary<string, double> Values { get; set; } = new();

    public Dictionary<string, CalibrationTable> Tables { get; set; } = new();

    public List<string> Notes { get; set; } = new();

    /// <summary>A measured number. One that is no number (NaN, infinite) is left out: JSON has no way to write it.</summary>
    public CalibrationRecord Value(string name, double value)
    {
        if (double.IsFinite(value))
            Values[name] = Math.Round(value, 4);
        return this;
    }

    /// <summary>A yes or no, as 1 or 0.</summary>
    public CalibrationRecord Value(string name, bool value) => Value(name, value ? 1 : 0);

    /// <summary>One row of the table <paramref name="table"/>, made with these columns the first time. A number not
    /// measured is NaN (written "NaN" in the history file).</summary>
    public CalibrationRecord Row(string table, string[] columns, params double[] values)
    {
        if (!Tables.TryGetValue(table, out var t))
            Tables[table] = t = new CalibrationTable { Columns = columns.ToList() };
        t.Rows.Add(values.Select(v => double.IsFinite(v) ? Math.Round(v, 4) : double.NaN).ToArray());
        return this;
    }

    /// <summary>Lines in words (a result several lines long gives one note a line); empty lines are left out.</summary>
    public CalibrationRecord Note(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return this;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            Notes.Add(line);
        return this;
    }

    /// <summary>The value named, or null when this record has none.</summary>
    public double? Get(string name) => Values.TryGetValue(name, out var v) ? v : null;
}
