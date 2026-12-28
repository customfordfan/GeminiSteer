// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>One number on the temporary tuning page: its key, what it says on screen, its value by default (the one the
/// code has always used) and the range it may be set in.</summary>
public sealed record TuningNumber(string Key, string Group, string Name, string Help, string Unit, double Default,
    double Min, double Max, double Step);

/// <summary>
/// TEMPORARY (fork only; Docs/TEMPORARY_TUNING.md says how to remove it): the learning numbers of steering for the
/// implement that the tuning page may change while the first field drives are being tuned. With every value at its
/// default the steering is what it is without this. One object, never changed: a change is a new one.
/// </summary>
public sealed record TemporaryTuning
{
    public static readonly IReadOnlyList<TuningNumber> Numbers =
    [
        new("driftSeconds", "Trusting the measurements", "How long GPS drift lasts",
            "How long a slow wander of the GPS is expected to last.", "s", 60, 30, 120, 10),
        new("implHeading", "Trusting the measurements", "Implement heading trust",
            "Smaller: the implement board's compass direction is believed more.", "°", 0.2, 0.1, 0.4, 0.05),
        new("implSlip", "How fast slip may change", "Implement slip speed",
            "The main side-hill number. Higher follows a changing slide faster but gets jumpier.", "°", 0.8, 0.4, 1.6, 0.1),
        new("slipStart", "How fast slip may change", "Starting slip guess",
            "How big a slide is expected before anything is measured.", "°", 2, 1, 3, 0.25),
        new("rearSlip", "How fast slip may change", "Tractor rear slide allowance",
            "The same idea for the tractor's own rear end.", "°", 0.2, 0.1, 0.4, 0.05),
        new("holdAfterTurn", "How fast slip may change", "GPS drift held after a U-turn",
            "Distance after a turn over which the app does not blame the turn's error on GPS drift.", "m", 30, 15, 60, 5),
        new("beatPercent", "How careful the learning is", "How much better a correction must be",
            "Higher is more cautious.", "%", 10, 5, 20, 1),
        new("beatSeconds", "How careful the learning is", "How long it must keep winning",
            "Before a learned correction is used.", "s", 30, 15, 60, 5),
        new("trialSeconds", "How careful the learning is", "Advanced model test length",
            "Time steering with and without it before it is trusted.", "s", 60, 40, 120, 10),
        new("trialHarm", "How careful the learning is", "Stop a test at once if worse",
            "Times the usual distance from the line. Lower stops sooner.", "×", 2, 1.5, 3, 0.25),
        new("trainMinutes", "How careful the learning is", "First advanced training after",
            "Driving time before it first trains; then every twice this.", "min", 1, 0.5, 2, 0.25),
        new("settleSeconds", "Steering feel", "Wait before steering for the implement",
            "After AutoSteer goes on.", "s", 3, 2, 6, 0.5),
        new("lookAhead", "Steering feel", "Look-ahead for learned slip",
            "How far ahead, in time, learned slip is taken into account.", "s", 2.5, 1.5, 4, 0.25),
    ];

    public double DriftSeconds { get; init; } = 60;
    public double ImplementHeadingDeg { get; init; } = 0.2;
    public double ImplementSlipDeg { get; init; } = 0.8;
    public double SlipStartDeg { get; init; } = 2;
    public double RearSlipDeg { get; init; } = 0.2;
    public double HoldAfterTurnM { get; init; } = 30;
    public double BeatPercent { get; init; } = 10;
    public double BeatSeconds { get; init; } = 30;
    public double TrialSeconds { get; init; } = 60;
    public double TrialHarm { get; init; } = 2;
    public double TrainMinutes { get; init; } = 1;
    public double SettleSeconds { get; init; } = 3;
    public double LookAheadSeconds { get; init; } = 2.5;

    public static readonly TemporaryTuning Default = new();

    /// <summary>The share of the plain method's score a correction must be under.</summary>
    public double BeatShare => (100 - BeatPercent) / 100;

    public double Get(string key) => key switch
    {
        "driftSeconds" => DriftSeconds,
        "implHeading" => ImplementHeadingDeg,
        "implSlip" => ImplementSlipDeg,
        "slipStart" => SlipStartDeg,
        "rearSlip" => RearSlipDeg,
        "holdAfterTurn" => HoldAfterTurnM,
        "beatPercent" => BeatPercent,
        "beatSeconds" => BeatSeconds,
        "trialSeconds" => TrialSeconds,
        "trialHarm" => TrialHarm,
        "trainMinutes" => TrainMinutes,
        "settleSeconds" => SettleSeconds,
        "lookAhead" => LookAheadSeconds,
        _ => double.NaN,
    };

    /// <summary>This with one number changed; null when the key is none or the value is outside its range.</summary>
    public TemporaryTuning? With(string key, double value)
    {
        TuningNumber? n = null;
        foreach (var x in Numbers) if (x.Key == key) n = x;
        if (n is null || !(value >= n.Min && value <= n.Max)) return null;
        return key switch
        {
            "driftSeconds" => this with { DriftSeconds = value },
            "implHeading" => this with { ImplementHeadingDeg = value },
            "implSlip" => this with { ImplementSlipDeg = value },
            "slipStart" => this with { SlipStartDeg = value },
            "rearSlip" => this with { RearSlipDeg = value },
            "holdAfterTurn" => this with { HoldAfterTurnM = value },
            "beatPercent" => this with { BeatPercent = value },
            "beatSeconds" => this with { BeatSeconds = value },
            "trialSeconds" => this with { TrialSeconds = value },
            "trialHarm" => this with { TrialHarm = value },
            "trainMinutes" => this with { TrainMinutes = value },
            "settleSeconds" => this with { SettleSeconds = value },
            "lookAhead" => this with { LookAheadSeconds = value },
            _ => null,
        };
    }
}
