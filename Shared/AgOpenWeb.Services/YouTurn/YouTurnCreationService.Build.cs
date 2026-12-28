// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.YouTurn;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// A U-turn build that stops between its tries and goes on later (fork only). One turn is many tries:
/// for a front implement's centre and then for the pivot, each seated back from a hard fence, off a bend
/// or an obstacle a few metres at a time, then along the pass, then the teardrop; each try is a turn
/// built and checked. All of it ran inside one GPS cycle, before the cycle steers: on a tester's field
/// (Couto da Ribeira, pass 28R before Inner 1, the Puma with the 8 m front boom planned for, the snake;
/// 1 Dec 2026) the first turn looked for after AutoSteer went on took 1.7 s in the cloud (0.9 s for the
/// boom, 0.8 s for the pivot), and the 1 s guard ("no GPS/guidance update for over 1 s", #169) took
/// AutoSteer off. The state machine now gives a build the live cycle's time
/// (<see cref="YouTurnStateMachine.LiveCyclePlanningBudget"/>) and goes on with it in the next cycle.
/// </summary>
/// <remarks>
/// Thread: the caller's. The state machine starts and runs builds in the GPS cycle, on the pipeline's
/// worker thread, and a stopped build is gone on with there; nothing here runs on another thread. While
/// a build is stopped, the service's working fields of a build (the turn input, the destination passes
/// and their ends, the generator's failure, the slid try, the teardrop's turning, where the turn made found
/// the end of its pass) may be used by another
/// call on the service, so they are put aside with the build when it stops and put back when it goes on
/// (<see cref="Scratch"/>).
/// </remarks>
public partial class YouTurnCreationService
{
    /// <summary>
    /// Start a turn build (<see cref="CreateTurnPath"/>'s, the same inputs); nothing is built until it
    /// runs (<see cref="TurnBuild.RunUntil"/>, <see cref="TurnBuild.RunToEnd"/>). <paramref name="guidance"/>
    /// and <paramref name="turn"/> are read as each try is made: a build gone on with in another cycle reads
    /// them as they are then, which the caller keeps as they were for it (the same end, the same pass).
    /// </summary>
    public TurnBuild StartTurnBuild(
        Position currentPosition,
        Models.Track.Track selectedTrack,
        double headingRadians,
        double abHeading,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        double headlandDistance,
        IReadOnlyList<Vec3>? cropLine = null)
    {
        TurnPathBuilds++;
        return new TurnBuild(this, CreateTurnPathSteps(currentPosition, selectedTrack, headingRadians, abHeading,
            boundary, headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance, cropLine));
    }

    // The build running now (inside RunUntil), for its clock; null between runs.
    private TurnBuild? _running;

    /// <summary>The running build's own clock (Stopwatch ticks it has run), else the Stopwatch's: the build's
    /// log lines say how long its parts took to build, not how long they waited for the next cycle.</summary>
    private long BuildClock() => _running?.RunTicks ?? Stopwatch.GetTimestamp();

    private double BuildMsSince(long started) => (BuildClock() - started) * 1000.0 / Stopwatch.Frequency;

    /// <summary>The service's working fields of a build, put aside while a build is stopped.</summary>
    private struct Scratch
    {
        public YouTurnCreationInput Input;
        public List<Vec3>? StraightDestination, BentDestination, DestinationWithRunOn;
        public (double PercentRemoved, bool StartKept, bool EndKept, bool StartIsEnd, bool EndIsEnd) DestinationEnds;
        public string? FailReason;
        public TurnFailure FailKind;
        public double OutsideBy;
        public bool NeverFitted;
        public SlidTry? Slid;
        public double TeardropTotalTurn;
        public MadeEnd? MadeEnd;
    }

    private Scratch TakeScratch() => new()
    {
        Input = _currentInput,
        StraightDestination = _straightDestination,
        BentDestination = _bentDestination,
        DestinationWithRunOn = _destinationWithRunOn,
        DestinationEnds = _destinationEnds,
        FailReason = _failReason,
        FailKind = _failKind,
        OutsideBy = _outsideBy,
        NeverFitted = _neverFitted,
        Slid = _slidTry,
        TeardropTotalTurn = _teardropTotalTurn,
        MadeEnd = _madeEnd,
    };

    private void PutBack(in Scratch s)
    {
        _currentInput = s.Input;
        _straightDestination = s.StraightDestination;
        _bentDestination = s.BentDestination;
        _destinationWithRunOn = s.DestinationWithRunOn;
        _destinationEnds = s.DestinationEnds;
        _failReason = s.FailReason;
        _failKind = s.FailKind;
        _outsideBy = s.OutsideBy;
        _neverFitted = s.NeverFitted;
        _slidTry = s.Slid;
        _teardropTotalTurn = s.TeardropTotalTurn;
        _madeEnd = s.MadeEnd;
    }

    /// <summary>
    /// One turn build, run a few tries at a time (<see cref="StartTurnBuild"/>). Done once
    /// <see cref="Result"/> is set; a build no longer wanted is simply dropped.
    /// </summary>
    public sealed class TurnBuild
    {
        private readonly YouTurnCreationService _owner;
        private IEnumerator<TurnPathResult?>? _steps;
        private Scratch _scratch;
        private bool _stopped;      // stopped between two tries, its scratch put aside
        private bool _isRunning;
        private long _runStartedAt; // Stopwatch timestamp of this run's start
        private long _ranBefore;    // Stopwatch ticks of the runs before this one

        internal TurnBuild(YouTurnCreationService owner, IEnumerable<TurnPathResult?> steps)
        {
            _owner = owner;
            _steps = steps.GetEnumerator();
        }

        /// <summary>The turn built (or not), once the build has ended; null before.</summary>
        public TurnPathResult? Result { get; private set; }

        /// <summary>How many times it stopped between two tries, to go on later.</summary>
        public int Stops { get; private set; }

        /// <summary>How long it has run, ms: not the time it waited between runs.</summary>
        public double RunMs => RunTicks * 1000.0 / Stopwatch.Frequency;

        // Stopwatch ticks the build has run: the runs before this one, and this one so far.
        internal long RunTicks => _ranBefore + (_isRunning ? Stopwatch.GetTimestamp() - _runStartedAt : 0);

        /// <summary>
        /// Make its tries until it ends, or until <paramref name="deadline"/> (a Stopwatch timestamp) has
        /// passed at the end of a try: at least one try, so a build always ends. True when it has ended
        /// (<see cref="Result"/>). A build that threw is not run again.
        /// </summary>
        public bool RunUntil(long deadline)
        {
            if (Result != null) return true;
            if (_steps == null) throw new InvalidOperationException("The turn build failed earlier");
            var owner = _owner;
            var outer = owner._running;
            owner._running = this;
            _runStartedAt = Stopwatch.GetTimestamp();
            _isRunning = true;
            if (_stopped)
            {
                owner.PutBack(_scratch);
                _stopped = false;
            }
            try
            {
                while (_steps.MoveNext())
                {
                    if (_steps.Current is { } result)
                    {
                        Result = result;
                        _steps.Dispose();
                        _steps = null;
                        return true;
                    }
                    if (Stopwatch.GetTimestamp() >= deadline)
                    {
                        _scratch = owner.TakeScratch();
                        _stopped = true;
                        Stops++;
                        return false;
                    }
                }
                // Every list of steps ends with its result: one that ends without is a fault here.
                throw new InvalidOperationException("The turn build ended without a result");
            }
            catch
            {
                _steps?.Dispose();
                _steps = null;
                throw;
            }
            finally
            {
                _ranBefore += Stopwatch.GetTimestamp() - _runStartedAt;
                _isRunning = false;
                owner._running = outer;
            }
        }

        /// <summary>Every try in this call: the build's result.</summary>
        public TurnPathResult RunToEnd()
        {
            RunUntil(long.MaxValue);
            return Result!.Value;
        }
    }
}
