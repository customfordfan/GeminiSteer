// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using System.Collections.Generic;

namespace AgOpenWeb.Models.YouTurn
{
    /// <summary>
    /// Why no turn was built (<see cref="YouTurnCreationOutput.Failure"/>), for the operator's
    /// message: only <see cref="DoesNotFit"/> means the turn does not fit at this end (fork only).
    /// </summary>
    public enum TurnFailure
    {
        /// <summary>A turn was built.</summary>
        None,
        /// <summary>No turn of the right shape fits at this end (the arc, its landing, the radius).</summary>
        DoesNotFit,
        /// <summary>The pass crosses the turn line within 3 m of the tractor, or not at all ahead of it
        /// (the tractor at the turn line or past it): too late to turn at this end.</summary>
        TooLate,
    }

    /// <summary>
    /// Output data from U-turn path creation.
    /// </summary>
    public class YouTurnCreationOutput
    {
        /// <summary>
        /// True if turn was successfully created.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Reason for failure (if Success = false).
        /// </summary>
        public string FailureReason { get; set; }

        /// <summary>
        /// The kind of failure (if Success = false): the operator is told that no turn fits only
        /// for <see cref="TurnFailure.DoesNotFit"/> (fork only).
        /// </summary>
        public TurnFailure Failure { get; set; }

        /// <summary>
        /// Generated U-turn path points.
        /// </summary>
        public List<Vec3> TurnPath { get; set; } = new List<Vec3>();

        /// <summary>
        /// True if turn goes to same curve/line (doubling back).
        /// False if turn goes to next offset line.
        /// </summary>
        public bool IsOutSameCurve { get; set; }

        /// <summary>
        /// True when the path is the wide turn (two quarter circles joined by the turn line),
        /// not one shape square to the track.
        /// </summary>
        public bool IsWideTurn { get; set; }

        /// <summary>
        /// True if vehicle continues same direction (straight through headland).
        /// </summary>
        public bool IsGoingStraightThrough { get; set; }

        /// <summary>
        /// True if turn is out of bounds (intersects boundaries).
        /// </summary>
        public bool IsOutOfBounds { get; set; }

        /// <summary>
        /// Distance from pivot to turn line at start of turn.
        /// </summary>
        public double DistancePivotToTurnLine { get; set; }

        /// <summary>
        /// Closest point on turn line where turn starts.
        /// </summary>
        public Vec3 InClosestTurnPoint { get; set; }

        /// <summary>
        /// Closest point on turn line where turn ends.
        /// </summary>
        public Vec3 OutClosestTurnPoint { get; set; }

        /// <summary>
        /// Where the path leaves the current pass: the first point of the arc, before the
        /// entry leg was prepended. Null when the path has no entry leg.
        /// </summary>
        public Vec3? ArcStart { get; set; }

        /// <summary>
        /// Where the path lands on the next pass: the last point of the arc, before the exit leg
        /// along the next pass was added. Null when the path has no exit leg.
        /// </summary>
        public Vec3? Landing { get; set; }

        /// <summary>
        /// When no arc fitted inside the turn line anywhere along the pass: how far the best try
        /// still fell outside it, in metres (the least, over every start tried and both shapes).
        /// Null for any other failure, and when the turn was built.
        /// </summary>
        public double? OutsideTurnLineBy { get; set; }

        /// <summary>
        /// The pass's first point (index in <see cref="YouTurnCreationInput.GuidancePoints"/>) outside
        /// the turn area at the end the turn was made at; -1 when not found.
        /// </summary>
        public int TurnLineEndIndex { get; set; } = -1;
    }
}
