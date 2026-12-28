// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using CommunityToolkit.Mvvm.ComponentModel;

using AgOpenWeb.Models.YouTurn;

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// Guidance and steering algorithm configuration.
/// Replaces: steering parts of VehicleConfiguration.cs + YouTurnConfiguration.cs
/// </summary>
public class GuidanceConfig : SettingsObject
{
    // Algorithm selection
    private bool _isPurePursuit = true;
    public bool IsPurePursuit
    {
        get => _isPurePursuit;
        set
        {
            SetProperty(ref _isPurePursuit, value);
            OnPropertyChanged(nameof(IsStanley));
        }
    }

    public bool IsStanley => !IsPurePursuit;

    /// <summary>
    /// Reset the steering-tuning values the AutoSteer panel edits (algorithm, look-ahead,
    /// integral, Stanley gains, U-turn compensation) to the new-profile defaults
    /// (VehicleProfileService). The AutoSteer panel's "Reset to defaults" calls this
    /// alongside AutoSteerConfig.ResetToDefaults (#99).
    /// </summary>
    public void ResetSteeringTuning()
    {
        IsPurePursuit = true;
        GoalPointLookAheadHold = 3.0;
        GoalPointLookAheadMult = 1.5;
        PurePursuitIntegralGain = 0.0;
        StanleyDistanceErrorGain = 1.0;
        StanleyHeadingErrorGain = 1.0;
        UTurnCompensation = 1.0;
    }

    /// <summary>
    /// U-turn compensation as the AutoSteer panel shows it: percent change from 1.0
    /// (AgOpenGPS FormSteer shows the same multiplier as ×10 − 10).
    /// </summary>
    public static double UTurnCompensationToPercent(double multiplier) => (multiplier - 1.0) * 100.0;
    public static double UTurnCompensationFromPercent(double percent) => 1.0 + percent / 100.0;

    // Look-ahead parameters (both algorithms)
    private double _goalPointLookAheadHold = 3.0; // AgOpenGPS setVehicle_goalPointLookAheadHold
    public double GoalPointLookAheadHold
    {
        get => _goalPointLookAheadHold;
        set => Set(ref _goalPointLookAheadHold, value);
    }

    private double _goalPointLookAheadMult = 1.5; // AgOpenGPS setVehicle_goalPointLookAheadMult
    public double GoalPointLookAheadMult
    {
        get => _goalPointLookAheadMult;
        set => Set(ref _goalPointLookAheadMult, value);
    }

    private double _goalPointAcquireFactor = 0.9; // AgOpenGPS setVehicle_goalPointAcquireFactor (#110)
    public double GoalPointAcquireFactor
    {
        get => _goalPointAcquireFactor;
        set => Set(ref _goalPointAcquireFactor, value);
    }

    private double _minLookAheadDistance = 2.0;
    public double MinLookAheadDistance
    {
        get => _minLookAheadDistance;
        set => Set(ref _minLookAheadDistance, value);
    }

    // Pure Pursuit specific
    private double _purePursuitIntegralGain = 0.0;
    public double PurePursuitIntegralGain
    {
        get => _purePursuitIntegralGain;
        set => Set(ref _purePursuitIntegralGain, value);
    }

    // Stanley specific
    private double _stanleyDistanceErrorGain = 1.0; // AgOpenGPS stanleyDistanceErrorGain
    public double StanleyDistanceErrorGain
    {
        get => _stanleyDistanceErrorGain;
        set => Set(ref _stanleyDistanceErrorGain, value);
    }

    private double _stanleyHeadingErrorGain = 1.0;
    public double StanleyHeadingErrorGain
    {
        get => _stanleyHeadingErrorGain;
        set => Set(ref _stanleyHeadingErrorGain, value);
    }

    private double _stanleyIntegralGainAB = 0.0;
    public double StanleyIntegralGainAB
    {
        get => _stanleyIntegralGainAB;
        set => Set(ref _stanleyIntegralGainAB, value);
    }

    private double _stanleyIntegralDistanceAwayTriggerAB = 0.3;
    public double StanleyIntegralDistanceAwayTriggerAB
    {
        get => _stanleyIntegralDistanceAwayTriggerAB;
        set => Set(ref _stanleyIntegralDistanceAwayTriggerAB, value);
    }

    // U-Turn settings (merged from YouTurnConfiguration)
    private double _uTurnRadius = 8.0;
    public double UTurnRadius
    {
        get => _uTurnRadius;
        set => Set(ref _uTurnRadius, value);
    }

    private double _uTurnExtension = 20.0;
    public double UTurnExtension
    {
        get => _uTurnExtension;
        set => Set(ref _uTurnExtension, value);
    }

    // A distance in from the fence, never out: a negative one (the settings box takes it) put the
    // turn line outside the field, and every turn with it (refused: SettingRules).
    public const double DefaultUTurnDistanceFromBoundary = 2.0;
    private double _uTurnDistanceFromBoundary = DefaultUTurnDistanceFromBoundary;
    public double UTurnDistanceFromBoundary
    {
        get => _uTurnDistanceFromBoundary;
        set => Set(ref _uTurnDistanceFromBoundary, value);
    }

    // Going around obstacles chosen as Go around (ObstacleDetour): the tightest the pass bends
    // round one, and the room kept between the implement and the obstacle (0.3 m at least:
    // GoAroundPasses.MinMargin). Saved with the tool profile, as the U-turn settings are.
    private double _goAroundRadius = 6.0;
    public double GoAroundRadius
    {
        get => _goAroundRadius;
        set => Set(ref _goAroundRadius, value);
    }

    private double _goAroundMargin = 1.0;
    public double GoAroundMargin
    {
        get => _goAroundMargin;
        set => Set(ref _goAroundMargin, value);
    }

    // Where a pass leaves the turn area and comes back within this many metres, across the
    // headland only (inside the field, outside the headland line and every obstacle), the
    // U-turn is planned beyond that gap and the pass is driven on through it with the sections
    // off: a narrow tip of the field, a notch in its edge. 0 turns at the first crossing.
    // A value that is no length (not a number, infinite, negative) is refused (its rule in
    // SettingRules): every "longer than the setting" test is false for one that is not a number,
    // so a gap of any length was crossed.
    private double _uTurnCrossGap = 0.0;
    public double UTurnCrossGap
    {
        get => _uTurnCrossGap;
        set => Set(ref _uTurnCrossGap, value);
    }

    // How AutoSteer joins a new line (engaged, the line moved a pass or another track chosen)
    // with the tractor in the headland: at the nearest point, as AgOpenGPS (the default), by
    // asking the operator, or through the headland to the start of the pass. Fork only.
    private LineEntryMode _lineEntryMode = LineEntryMode.Nearest;
    public LineEntryMode LineEntryMode
    {
        get => _lineEntryMode;
        set => Set(ref _lineEntryMode, value);
    }

    // How far the implement runs straight on the new pass before it reaches the headland line
    // when the line is joined at the start of the pass (m). A front implement's reach ahead of
    // the tractor is added to it.
    private double _lineEntryStraight = DefaultLineEntryStraight;
    public double LineEntryStraight
    {
        get => _lineEntryStraight;
        set => Set(ref _lineEntryStraight, value);
    }

    public const double DefaultLineEntryStraight = 3.0;

    // At a dead end (no U-turn fits at the end of the pass), a way through the headland to a pass
    // still to do is looked for and offered (the default), driven without asking, or not looked
    // for. Fork only.
    public const DeadEndWayMode DefaultDeadEndWay = DeadEndWayMode.Ask;
    private DeadEndWayMode _deadEndWay = DefaultDeadEndWay;
    public DeadEndWayMode DeadEndWay
    {
        get => _deadEndWay;
        set => Set(ref _deadEndWay, value);
    }

    // With a front implement (a combine's header too), U-turns and the way onto a pass are planned
    // for the implement's centre, the tractor following it as a trailer follows its hitch
    // (YouTurnCreationService.FrontTool.cs), not for the pivot with the implement swinging
    // outside it. Off unless the operator turns it on. Fork only.
    private bool _uTurnForFrontTool;
    public bool UTurnForFrontTool
    {
        get => _uTurnForFrontTool;
        set => SetProperty(ref _uTurnForFrontTool, value);
    }

    // With a trailed implement (TBT too), the exit of a U-turn is swung wide: the tractor goes past
    // the next pass and comes back onto it, so the implement is square on the pass when the
    // tractor is (TrailedExitSwing, YouTurnCreationService.TrailedTool.cs), not 15 to 20 m on.
    // Off unless the operator turns it on. Fork only.
    private bool _uTurnForTrailedTool;
    public bool UTurnForTrailedTool
    {
        get => _uTurnForTrailedTool;
        set => SetProperty(ref _uTurnForTrailedTool, value);
    }

    // With that choice, the whole turn sized for the trailed implement where the passes are far
    // enough apart: the tractor's arc opened to the radius that keeps the implement's working
    // centre on the U-turn radius, and the exit's swing part of the shape (TrailedOpenTurn,
    // YouTurnCreationService.TrailedOpen.cs). Has no effect without UTurnForTrailedTool.
    // Off unless the operator turns it on. Fork only.
    private bool _uTurnTrailedOpen;
    public bool UTurnTrailedOpen
    {
        get => _uTurnTrailedOpen;
        set => SetProperty(ref _uTurnTrailedOpen, value);
    }

    /// <summary>
    /// Sets the two choices above together. The GPS cycle reads them while a screen or a profile
    /// sets them, so they are written in the order that leaves the choice in force, at every
    /// moment, the one before or the one asked for and never a third: the whole-turn flag first
    /// when the swing is on at the end (alone it does nothing), the swing first when it goes off.
    /// Set one after the other the other way, a change from the tractor to the whole turn was the
    /// swung exit alone for a moment, and a turn planned in that moment was that one.
    /// </summary>
    public void SetUTurnForTrailedTool(bool swingExit, bool wholeTurn)
    {
        if (swingExit)
        {
            UTurnTrailedOpen = wholeTurn;
            UTurnForTrailedTool = true;
        }
        else
        {
            UTurnForTrailedTool = false;
            UTurnTrailedOpen = wholeTurn;
        }
    }

    // Where an obstacle stops the pass (a turn before it, or one it seated back), the teardrop U-turn
    // onto the pass beside when it leaves less to do: it loops the other way, into the room on the
    // free side, and reaches one radius past where it leaves the pass (TeardropTurnGeometry,
    // YouTurnCreationService.Teardrop.cs). With skip worked passes, the snake also looks at the pass
    // beside when the order's pass has no turn there. Off unless the operator turns it on. Fork only.
    private bool _uTurnTeardrop;
    public bool UTurnTeardrop
    {
        get => _uTurnTeardrop;
        set => SetProperty(ref _uTurnTeardrop, value);
    }

    // With the sections off in the headland (Tool.IsHeadlandSectionControl), a U-turn at the field's
    // edge made as near the crop as the implement allows, not at the turn line: the implement off
    // the crop before it leaves its pass, and straight on the next pass the line entry's straight
    // before it comes back onto the crop (YouTurnCreationService.NearCrop.cs). The headland is not
    // worked on the passes, so driving on to the turn line is time spent for nothing. Off unless
    // the operator turns it on. Fork only.
    private bool _uTurnNearCrop;
    public bool UTurnNearCrop
    {
        get => _uTurnNearCrop;
        set => SetProperty(ref _uTurnNearCrop, value);
    }

    // The ranges of these (their rules in SettingRules), whoever writes them: a profile written by
    // hand with a huge straight or bend radius held up the GPS cycle (the way onto the pass and the
    // bend round an obstacle are built a point every 0.25 m).
    public const double MaxLineEntryStraight = 50.0;
    public const double MinGoAroundRadius = 1.0, MaxGoAroundRadius = 50.0;
    public const double MinGoAroundMargin = 0.3, MaxGoAroundMargin = 10.0;
    public const double MaxUTurnCrossGap = 500.0;

    // Sagitta (offset-semicircle) by default — matches Twol, which dropped Dubins
    // for U-turns because the shortest-path solution loops ("np" shape) whenever the
    // next row is closer than 2× the turn radius. SagittaStyle == 0, so profiles
    // persisted under the old numbering (0 = Albin/Dubins) land on Sagitta with no
    // migration. Dubins survives only as the internal >2R wide-turn fallback.
    private int _uTurnStyle = (int)YouTurnType.SagittaStyle;
    public int UTurnStyle
    {
        get => _uTurnStyle;
        set => Set(ref _uTurnStyle, value);
    }

    private double _uTurnCompensation = 1.0;
    public double UTurnCompensation
    {
        get => _uTurnCompensation;
        set => Set(ref _uTurnCompensation, value);
    }

    /// <summary>The longest U-turn the search planner makes, the whole turn in metres, as the operator sees it on
    /// the map (Plans/UTURN_PLANNER_BUILD_PLAN.md: 400 m refuses nothing of the corpus's 181,000 turns; the
    /// operator lowers it). A longer turn is refused with the length it needs and this setting. Read only with the
    /// planner switched on.</summary>
    public const double DefaultMaxTurnLength = 400.0;
    private double _maxTurnLength = DefaultMaxTurnLength;
    public double MaxTurnLength
    {
        get => _maxTurnLength;
        set => Set(ref _maxTurnLength, value);
    }

    private int _uTurnSmoothing = 14;
    public int UTurnSmoothing
    {
        get => _uTurnSmoothing;
        set => Set(ref _uTurnSmoothing, value);
    }

    // Tram Lines
    private int _tramPasses = 3;
    public int TramPasses
    {
        get => _tramPasses;
        set => Set(ref _tramPasses, value);
    }

    private bool _tramDisplay = true;
    public bool TramDisplay
    {
        get => _tramDisplay;
        set => SetProperty(ref _tramDisplay, value);
    }

    private int _tramLine = 1;
    public int TramLine
    {
        get => _tramLine;
        set => Set(ref _tramLine, value);
    }

    // Individual finite row paths (PR #292 / Issue #954)
    public const double DefaultRowCaptureDistance = 1.5;
    public const double DefaultRowCaptureHeadingDegrees = 30.0;

    private bool _isAutoSelectRowEnabled = true; // always the closest line: no setting on the screen
    /// <summary>When enabled, engaging AutoSteer automatically selects the nearest qualifying
    /// finite row track within <see cref="RowCaptureDistance"/> and <see cref="RowCaptureHeadingDegrees"/>.
    /// Never engages AutoSteer by itself.</summary>
    public bool IsAutoSelectRowEnabled
    {
        get => _isAutoSelectRowEnabled;
        set => SetProperty(ref _isAutoSelectRowEnabled, value);
    }

    private double _rowCaptureDistance = DefaultRowCaptureDistance;
    /// <summary>Maximum lateral capture distance (metres) for automatic nearest-row acquisition
    /// and capture-loss disengagement while steering in nearest-row mode.</summary>
    public double RowCaptureDistance
    {
        get => _rowCaptureDistance;
        set => Set(ref _rowCaptureDistance, value);
    }

    private double _rowCaptureHeadingDegrees = DefaultRowCaptureHeadingDegrees;
    /// <summary>Maximum heading difference (degrees, either direction along the row) for
    /// automatic nearest-row acquisition.</summary>
    public double RowCaptureHeadingDegrees
    {
        get => _rowCaptureHeadingDegrees;
        set => Set(ref _rowCaptureHeadingDegrees, value);
    }
}
