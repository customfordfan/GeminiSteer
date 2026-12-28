// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.YouTurn;

using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// The way through the headland at a dead end (fork only; <c>GuidanceConfig.DeadEndWay</c>).
/// When no U-turn was made at the end of the pass ahead (<see cref="YouTurnStateMachine.NoTurnMadeAtThisEnd"/>)
/// and the crop's end is near, a forward-only way is searched for in the background: on along the
/// pass past the crop's end, through the headland and onto a pass still to do at its start
/// (<see cref="YouTurnCreationService.PrepareHeadlandWay"/>, <see cref="HeadlandWaySearch"/>), then
/// checked again on the real outlines (<see cref="YouTurnCreationService.HeadlandWayFits"/>). With
/// <see cref="DeadEndWayMode.Ask"/> it is offered (drawn dashed, a sound, two buttons) until the
/// tractor is where the end of the pass would stop AutoSteer; with <see cref="DeadEndWayMode.Drive"/>
/// it is driven from <see cref="DriveCommitSeconds"/> before it leaves the pass. A U-turn planned
/// meanwhile is taken instead. Driven, it is the cycle's way onto a line (the pipeline's line-entry
/// path): on the tractor's own pass until it leaves it, then for the pass it leads to
/// (<see cref="Action.SwitchPass"/>). Not taken, AutoSteer goes off at the end of the pass as before.
/// With no way to a pass still to do, the way may lead onto a pass already worked, to drive it back to its
/// far end and make the U-turn there onto one (phase 2b, <see cref="HeadlandWayFound.Then"/>: the pipeline
/// tells the U-turn planner, <see cref="YouTurnStateMachine.DriveBackAlong"/>).
///
/// <para><b>Thread.</b> The GPS cycle's worker owns every field: <see cref="Tick"/> runs there. The
/// search runs on the thread pool on an immutable <see cref="HeadlandWayInput"/> and hands back its
/// <see cref="HeadlandWayFound"/> through its task, which the cycle reads only once it has completed.
/// A search no longer wanted is cancelled and its result dropped. The search never runs in the cycle
/// (but in the tests that drive it cycle by cycle, <see cref="View.Inline"/>): a cycle waited for by its
/// caller (the scenario harnesses' synchronous cycles, the simulator's time-lapse on the host loop) was
/// held up to the whole <see cref="SearchBudgetMs"/>, and the data stopped for so long that "GPS data
/// lost" took AutoSteer off (the farm job harness at a dead end on Tapada da Casa, 1 Dec 2026).</para>
/// </summary>
internal sealed class HeadlandWayStep
{
    /// <summary>A search takes this long at most (ms): the tractor drives on meanwhile.</summary>
    internal const double SearchBudgetMs = 3000;

    /// <summary>With <see cref="DeadEndWayMode.Drive"/> the way is taken this long before it leaves the pass (s), and <see cref="DriveCommitMin"/> at least.</summary>
    internal const double DriveCommitSeconds = 3.0;
    internal const double DriveCommitMin = 20.0;

    /// <summary>The tractor moves this far before the crop's end is looked for again (m).</summary>
    private const double LookAgainAfter = 5.0;

    private readonly YouTurnStateMachine _youTurn;
    private readonly ILogger _logger;
    private readonly Func<HeadlandWayInput, CancellationToken, (HeadlandWayFound? Way, string Why)> _runSearch;

    /// <param name="search">The search (<see cref="HeadlandWaySearch.Run"/>); the tests give their own.</param>
    public HeadlandWayStep(YouTurnStateMachine youTurn, ILogger logger,
        Func<HeadlandWayInput, CancellationToken, (HeadlandWayFound? Way, string Why)>? search = null)
    {
        _youTurn = youTurn;
        _logger = logger;
        _runSearch = search ?? ((input, ct) => (HeadlandWaySearch.Run(input, ct, out string why), why));
    }

    /// <summary>What the cycle sees this time.</summary>
    /// <param name="Wanted">The way may be looked for: the setting on, AutoSteer on an open track
    /// with automatic U-turns, going forward, a headland line and a field, no U-turn planned or driven,
    /// no other way onto a line driven or offered.</param>
    /// <param name="WayDriven">The pipeline's way onto a line now (its line-entry path).</param>
    /// <param name="Inline">The search runs in the cycle, to its end, not in the background: only the
    /// tests that drive the way cycle by cycle (<c>GpsPipelineService.HeadlandWayInline</c>).</param>
    /// <param name="NoTurnHere">No U-turn was made at the end of the pass ahead (<see cref="YouTurnStateMachine.NoTurnMadeAtThisEnd"/>).</param>
    /// <param name="Blocked">The Go around obstacles with no room round them on this pass, which the way
    /// keeps out of as U-turn obstacles (<c>GoAroundPasses.CurrentBlocked</c>, their places in the
    /// field's list; null is none). Compared one by one: another set is another search.</param>
    /// <param name="IsPointCovered">The coverage map, read on the cycle's thread: a way found over the
    /// crop is checked on it again (phase 2). Null: the way keeps to the headland.</param>
    /// <param name="WorkedGeneration">The coverage map's <c>WorkedGeneration</c>: another one is a worked
    /// area cleared or replaced (a new job, another one loaded), and what was judged by the old one is
    /// judged again (Sourcery on fork #461).</param>
    internal readonly record struct View(
        DeadEndWayMode Mode, bool Wanted, bool Inline,
        Models.Track.Track? Track, int Pass, double Nudge, bool SameWay,
        Vec3 Pivot, double Speed,
        List<Vec3>? HeadlandLine, Boundary? Boundary, int SettingsStamp,
        List<Vec3>? WayDriven, bool NoTurnHere = false, IReadOnlyList<int>? Blocked = null,
        Func<double, double, bool>? IsPointCovered = null, int WorkedGeneration = 0);

    /// <summary>What the cycle does with the way this time.</summary>
    internal enum Action
    {
        None,
        /// <summary>The way is offered from now: the approach sound.</summary>
        Offered,
        /// <summary>The offer ended without an answer as the tractor came to the end of the pass.</summary>
        OfferEnded,
        /// <summary>Drive <see cref="Outcome.Way"/> (its path is the way onto a line, for the pass it starts on).</summary>
        Start,
        /// <summary>The way has left the tractor's pass: it is for <see cref="HeadlandWayFound.Pass"/> now
        /// (its path cut behind the tractor, <see cref="Trim"/>).</summary>
        SwitchPass,
        /// <summary>The way's path cut behind the tractor: drive <see cref="Outcome.Way"/>'s path from now.</summary>
        Trim,
        /// <summary>AutoSteer off with the alarm and <see cref="Outcome.Reason"/>.</summary>
        Stop,
    }

    internal readonly record struct Outcome(Action Action, HeadlandWayFound? Way = null, string? Reason = null)
    {
        public static readonly Outcome Nothing = new(Action.None);
    }

    private enum Phase { Idle, Searching, Found, Done }

    // Everything the search is made for. The track's points by their list: an edit of a track gives it
    // a new list (the GPS cycle may be reading the old one), as the cycle's other caches of a pass read it.
    // The worked area's generation: the passes still to do, the ground the way may cross and the map the
    // search reads are the job's worked area, so a worked area cleared or replaced drops a search being made
    // (its bits may have been cleared under it) or a way offered, and an end with no way is searched again
    // (Sourcery on fork #461). Painting does not change it.
    private readonly record struct Key(Models.Track.Track Track, List<Vec3> TrackPoints, int Pass, bool SameWay,
        double Nudge, long FieldStamp, int Settings, DeadEndWayMode Mode, ObstacleSet Blocked, int Worked);

    /// <summary>Obstacles by their places in the field's list, compared one by one: a number made of
    /// them can be the same for two sets ([0, 31] and [1, 0] gave one, Sourcery on fork #456).</summary>
    private readonly struct ObstacleSet(int[] places) : IEquatable<ObstacleSet>
    {
        private readonly int[]? _places = places;
        public ReadOnlySpan<int> Places => _places ?? Array.Empty<int>();
        public bool Equals(ObstacleSet other) => Places.SequenceEqual(other.Places);
        public override bool Equals(object? obj) => obj is ObstacleSet other && Equals(other);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (int place in Places) hash.Add(place);
            return hash.ToHashCode();
        }
    }

    private Key? _key;
    private Phase _phase;
    private Task<(HeadlandWayFound? Way, string Why)>? _search;
    private CancellationTokenSource? _cancel;
    private HeadlandWayFound? _found;
    private HeadlandWayFound? _offerShown; // the offer on the screen at the end of the last cycle
    private List<Vec3>? _foundDrawn;       // the way found, drawn from the crop's end
    private Vec2? _lookedAt;               // where the crop's end was last looked for, with none near
    private Key? _failedKey;               // the end a search found no way from: not searched again
    private Key? _timedOutKey;             // the end a search ran out of time at: searched once more
    private Vec2? _timedOutAt;             // where that search was made: the second one LookAgainAfter on
    private ObstacleSet _blocked = new(Array.Empty<int>()); // the blocked obstacles last seen, a copy
    private string? _notice;

    private HeadlandWayFound? _driven;     // the way being driven: the pipeline's line-entry path
    private HeadlandWayFound? _drivenWhole; // the same as it was when it started, before it was cut behind the tractor
    private int _drivenWorked;             // the worked area's generation it was checked on
    private int _drivenCut;                // the points of _drivenWhole cut behind the tractor so far
    private bool _switched;                // it has left the tractor's own pass
    private int _progress;                 // after that, the point of its path the tractor is at
    private long _drivenObstacles;         // the obstacles it was checked against
    private long _drivenField;             // the fence, the obstacles and the headland line it was found in
    private int _drivenSettings;           // the rig and the turn's settings it was found for

    /// <summary>A search is running in the background, not yet read by the cycle (the tests; read from
    /// their thread between cycles).</summary>
    public bool Searching => Volatile.Read(ref _search) is { IsCompleted: false };

    /// <summary>The way offered now (drawn dashed with the two buttons), or null.</summary>
    public HeadlandWayFound? Offer => _offerShown;

    /// <summary>The way offered now as it is drawn: from where the crop ends on the tractor's pass
    /// (the pass before it is the line itself, drawn already), or null.</summary>
    public List<Vec3>? OfferDrawn => _offerShown != null ? _foundDrawn : null;

    /// <summary>True while <paramref name="lineEntryPath"/> is the way through the headland.</summary>
    public bool Drives(List<Vec3>? lineEntryPath) => _driven != null && lineEntryPath != null && ReferenceEquals(lineEntryPath, _driven.Path);

    /// <summary>The operator's note, once: no way through the headland.</summary>
    public string? TakeNotice()
    {
        var n = _notice;
        _notice = null;
        return n;
    }

    /// <summary>
    /// The cycle's look at the way. <paramref name="prepare"/> makes the search's input when one is to
    /// start (called only then); <paramref name="answer"/> is the operator's answer to an offer this
    /// cycle, if any (it counts only for the offer that was on the screen).
    /// </summary>
    public Outcome Tick(in View v, Func<HeadlandWayInput?> prepare, bool? answer)
    {
        var offerSeen = _offerShown;
        _offerShown = null;

        // ── The way being driven ──
        if (_driven is { } driven)
        {
            if (!ReferenceEquals(v.WayDriven, driven.Path))
            {
                _logger.LogInformation("[HeadlandWay] The way to pass {Pass} {How}", GuidanceStep.PassName(driven.Pass),
                    _switched ? "is driven: the pass's line steers on" : "was dropped before it left the pass");
                _driven = null;
                Reset();
                return Outcome.Nothing;
            }
            if (v.Boundary != null && YouTurnCreationService.ObstacleStamp(v.Boundary) != _drivenObstacles)
            {
                _logger.LogInformation("[HeadlandWay] The obstacles changed under the way to pass {Pass}: AutoSteer off",
                    GuidanceStep.PassName(driven.Pass));
                _driven = null;
                Reset();
                return new Outcome(Action.Stop, Reason: ObstaclesChangedReason);
            }
            // The setting switched Off under it (U-turn tab › Dead end): the way is the feature's, and one left
            // steering went on through the headland after the operator turned the feature off (Sourcery on fork
            // #486). Stopped, not dropped: dropped in the headland, the line steered would take the tractor back
            // to its pass from wherever it is.
            if (v.Mode == DeadEndWayMode.Off)
            {
                _logger.LogInformation("[HeadlandWay] The way through the headland was switched off under the way to pass {Pass}: AutoSteer off",
                    GuidanceStep.PassName(driven.Pass));
                _driven = null;
                Reset();
                return new Outcome(Action.Stop, Reason: SwitchedOffReason);
            }
            // The fence, the headland line or the settings it was found for changed under it (another
            // outer boundary, the headland edited or switched off, another implement loaded): it was
            // found for what is no longer there, and could cross the crop or the moved fence (Sourcery on
            // fork #412). Stopped as for the obstacles; a U-turn being driven is not planned again either.
            long field = v.Boundary != null && v.HeadlandLine != null ? FieldStamp(v.Boundary, v.HeadlandLine) : 0;
            if (field != _drivenField || v.SettingsStamp != _drivenSettings)
            {
                _logger.LogInformation("[HeadlandWay] The {What} changed under the way to pass {Pass}: AutoSteer off",
                    field != _drivenField ? "boundary or the headland" : "settings it was found for", GuidanceStep.PassName(driven.Pass));
                _driven = null;
                Reset();
                return new Outcome(Action.Stop, Reason: FieldChangedReason);
            }
            // The job's worked area cleared or replaced under it (a new job, the worked area deleted, another
            // job loaded): the way was judged on the ground worked then, the crop it crosses and that under the
            // implement and the wheels. Checked again on the map as it is now, and stopped as for the fence
            // when it no longer keeps to the headland and the ground worked (Sourcery on fork #461). Only the
            // way still ahead is judged on the crop (`judgeFrom`: the point of the whole way the tractor is at,
            // its rig followed there from the start as it was driven): the stretch behind it crossed crop that
            // was worked then, and judged on the map cleared it stopped AutoSteer with the rest of the way in
            // the headland (Sourcery on fork #509).
            if (v.WorkedGeneration != _drivenWorked)
            {
                _drivenWorked = v.WorkedGeneration;
                string unfit = "no field";
                int judgeFrom = _switched ? _drivenCut + _progress : 0;
                if (v.HeadlandLine == null || v.Boundary == null
                    || !_youTurn.HeadlandWayFits(_drivenWhole!, v.HeadlandLine, v.Boundary, out unfit, v.IsPointCovered, judgeFrom))
                {
                    _logger.LogInformation("[HeadlandWay] The job's worked area changed under the way to pass {Pass} and the way no longer fits: {Why}; AutoSteer off",
                        GuidanceStep.PassName(driven.Pass), unfit);
                    _driven = null;
                    Reset();
                    return new Outcome(Action.Stop, Reason: WorkedChangedReason);
                }
                _logger.LogInformation("[HeadlandWay] The job's worked area changed under the way to pass {Pass}: checked again, it still fits",
                    GuidanceStep.PassName(driven.Pass));
            }
            if (!_switched && Along(v.Pivot, driven.Path[driven.PrefixCount]) >= 0)
            {
                _switched = true;
                _progress = driven.PrefixCount;
                _logger.LogInformation("[HeadlandWay] Left pass {From} into the headland for pass {To}",
                    GuidanceStep.PassName(v.Pass), GuidanceStep.PassName(driven.Pass));
                return new Outcome(Action.SwitchPass, CutBehind(driven));
            }
            if (_switched && GoneOn(v.Pivot)) return new Outcome(Action.Trim, CutBehind(driven));
            return Outcome.Nothing;
        }

        // ── Wanted, and for which end ──
        var blocked = v.Blocked ?? Array.Empty<int>();
        if (!SameObstacles(blocked, _blocked.Places))
            _blocked = new ObstacleSet(blocked.ToArray()); // only when they change: nothing allocated per fix
        Key? key = v.Wanted && v.Track != null && v.Boundary != null && v.HeadlandLine != null
            ? new Key(v.Track, v.Track.Points, v.Pass, v.SameWay, v.Nudge, FieldStamp(v.Boundary, v.HeadlandLine), v.SettingsStamp, v.Mode, _blocked,
                v.WorkedGeneration)
            : null;
        if (key != _key)
        {
            // A search that found no way is not made again for the same end (AutoSteer off and on
            // again there), unless what it was made for changed; another pass or track forgets it.
            if (key is { } k)
            {
                if (_failedKey is { } f && !SameEnd(f, k)) _failedKey = null;
                if (_timedOutKey is { } t && !SameEnd(t, k)) { _timedOutKey = null; _timedOutAt = null; }
            }
            if (_phase is Phase.Searching or Phase.Found && _key is { } was)
                _logger.LogInformation("[HeadlandWay] The way {What} is dropped: {Why}",
                    _phase == Phase.Found ? "found" : "being looked for",
                    key is not { } now ? "a U-turn, another way onto a line, or AutoSteer off"
                        : now with { Worked = was.Worked } == was ? "the job's worked area was cleared or replaced"
                        : "the pass, the field, the obstacles with no room round them or a setting changed");
            Reset();
            _key = key;
        }
        if (key == null) return Outcome.Nothing;

        switch (_phase)
        {
            case Phase.Idle:
            {
                if (!v.NoTurnHere || key == _failedKey) return Outcome.Nothing;
                var at = new Vec2(v.Pivot.Easting, v.Pivot.Northing);
                if (_lookedAt is { } last && GeometryMath.Distance(last, at) < LookAgainAfter) return Outcome.Nothing;
                // The search made once more after one that ran out of time waits as far on from it,
                // AutoSteer off and on again between the two too (Reset forgets _lookedAt).
                if (key == _timedOutKey && _timedOutAt is { } first && GeometryMath.Distance(first, at) < LookAgainAfter)
                    return Outcome.Nothing;
                _lookedAt = at;
                var input = prepare();
                if (input == null) return Outcome.Nothing;
                // The search made once more also looks back along a pass already worked when the search for a
                // pass still to do runs out of its time again: the first one left that out, for this one.
                if (key == _timedOutKey) input = input with { BackAlongAfterTimeOut = true };
                _logger.LogInformation("[HeadlandWay] No U-turn at the end of pass {Pass}: looking for a way through the headland to {Passes}{Back}",
                    GuidanceStep.PassName(v.Pass), string.Join(" ", input.Goals.Select(g => g.Pass).Distinct().Select(GuidanceStep.PassName)),
                    input.BackAlong is { Count: > 0 } back
                        ? ", or back along " + string.Join(" ", back.Select(g => $"{GuidanceStep.PassName(g.Pass)} (then {GuidanceStep.PassName(g.Then ?? g.Pass)})"))
                        : "");
                _phase = Phase.Searching;
                if (v.Inline)
                {
                    _search = Task.FromResult(_runSearch(input, CancellationToken.None));
                    goto case Phase.Searching;
                }
                var cancel = new CancellationTokenSource();
                _cancel = cancel;
                var ct = cancel.Token;
                var search = _runSearch;
                _search = Task.Run(() => search(input, ct));
                return Outcome.Nothing;
            }
            case Phase.Searching:
            {
                if (_search is not { IsCompleted: true } done) return Outcome.Nothing;
                _search = null;
                _phase = Phase.Done;
                if (done.IsFaulted)
                {
                    _logger.LogWarning(done.Exception, "[HeadlandWay] The search failed");
                    return Outcome.Nothing;
                }
                var (way, why) = done.Result;
                if (way == null)
                {
                    // Out of time is not no way: the first search in a process runs on code not yet
                    // compiled to its quickest (a U-turn's first build took 1.9 s, 0.4 s the second
                    // time, 1 Dec 2026), and the machine may have been busy. It is made once more,
                    // LookAgainAfter on; out of time a second time, it is no way.
                    if (HeadlandWaySearch.TimedOut(why) && key != _timedOutKey)
                    {
                        _logger.LogInformation("[HeadlandWay] No way through the headland from pass {Pass} yet: {Why}; looking once more",
                            GuidanceStep.PassName(v.Pass), why);
                        _timedOutKey = key;
                        _timedOutAt = _lookedAt;
                        _phase = Phase.Idle;
                        return Outcome.Nothing;
                    }
                    _logger.LogInformation("[HeadlandWay] No way through the headland from pass {Pass}: {Why}", GuidanceStep.PassName(v.Pass), why);
                    if (why != "cancelled") { _notice = NoWayNotice; _failedKey = key; }
                    return Outcome.Nothing;
                }
                if (!_youTurn.HeadlandWayFits(way, v.HeadlandLine!, v.Boundary!, out string unfit, v.IsPointCovered))
                {
                    _logger.LogInformation("[HeadlandWay] The way found to pass {Pass} does not pass the turn's checks: {Why} ({Search})",
                        GuidanceStep.PassName(way.Pass), unfit, why);
                    _notice = NoWayNotice;
                    _failedKey = key;
                    return Outcome.Nothing;
                }
                // Found: a later search at this end (AutoSteer off and on again) gets its own second try.
                _timedOutKey = null;
                _timedOutAt = null;
                _found = way;
                _foundDrawn = FromCropEnd(way);
                _phase = Phase.Found;
                _logger.LogInformation(string.Create(CultureInfo.InvariantCulture,
                    $"[HeadlandWay] Way through the headland{(way.WorkedLength > 0 ? " and over passes already worked" : "")} from pass {GuidanceStep.PassName(v.Pass)} to pass {GuidanceStep.PassName(way.Pass)}{(way.Then is { } then ? $", already worked, back along it to turn onto pass {GuidanceStep.PassName(then)} at its far end" : "")}: {way.Length:F0} m, {way.Milliseconds} ms, {why}; {(v.Mode == DeadEndWayMode.Ask ? "offered" : "driven from near the end of the pass")}"));
                if (v.Mode == DeadEndWayMode.Ask)
                {
                    if (Along(v.Pivot, way.Path[way.PrefixCount]) > OfferEndsAlong(way)) { _phase = Phase.Done; return Outcome.Nothing; }
                    _offerShown = way;
                    return new Outcome(Action.Offered, way);
                }
                goto case Phase.Found;
            }
            case Phase.Found:
            {
                var way = _found!;
                double along = Along(v.Pivot, way.Path[way.PrefixCount]);
                if (v.Mode == DeadEndWayMode.Ask)
                {
                    if (answer is { } take && ReferenceEquals(offerSeen, way))
                    {
                        _phase = Phase.Done;
                        _logger.LogInformation("[HeadlandWay] The operator {Answer} the way to pass {Pass}",
                            take ? "took" : "did not take", GuidanceStep.PassName(way.Pass));
                        return take && along < 0 ? StartDriving(way, in v) : Outcome.Nothing;
                    }
                    if (along > OfferEndsAlong(way))
                    {
                        _phase = Phase.Done;
                        _logger.LogInformation("[HeadlandWay] The way to pass {Pass} was not answered by the end of the pass", GuidanceStep.PassName(way.Pass));
                        return new Outcome(Action.OfferEnded, way);
                    }
                    _offerShown = way;
                    return Outcome.Nothing;
                }
                if (along >= -Math.Max(DriveCommitMin, DriveCommitSeconds * Math.Abs(v.Speed)))
                {
                    _phase = Phase.Done;
                    return along < 0 ? StartDriving(way, in v) : Outcome.Nothing;
                }
                return Outcome.Nothing;
            }
            default:
                return Outcome.Nothing;
        }
    }

    /// <summary>
    /// Where an offer ends, along the way from its start (m; negative before it): where the end of the
    /// pass stops AutoSteer when no way is taken (<see cref="GpsPipelineService.HeadlandEntryCheckAfter"/>
    /// past the crop's end), and half a metre before the start at the latest.
    /// </summary>
    internal static double OfferEndsAlong(HeadlandWayFound way) =>
        Math.Min(-0.5, GpsPipelineService.HeadlandEntryCheckAfter - way.ExitToStart);

    /// <summary>
    /// Drive <paramref name="way"/> from the tractor: the pass before it is left out of the path.
    /// The follower steers to the nearest point of its path, and the way's end, on a pass beside the
    /// tractor's, can come back near where the tractor's pass was when the way was looked for: kept,
    /// that stretch of the tractor's pass took the tractor back onto it at the end of the way.
    /// </summary>
    private Outcome StartDriving(HeadlandWayFound way, in View v)
    {
        var pivot = v.Pivot;
        int from = 0;
        while (from + 1 < way.PrefixCount && Along(pivot, way.Path[from + 1]) >= 0) from++;
        // The goal's index moves with the points left out, as when the way is cut behind the tractor: left as
        // it was, the check again on a worked area changed read the path that far past the goal, or past its
        // end (Sourcery on fork #509).
        if (from > 0)
            way = way with
            {
                Path = way.Path.GetRange(from, way.Path.Count - from),
                PrefixCount = way.PrefixCount - from,
                OnPassFrom = Math.Max(0, way.OnPassFrom - from),
            };
        _driven = way;
        _drivenWhole = way;
        _drivenWorked = v.WorkedGeneration;
        _drivenCut = 0;
        _switched = false;
        _drivenObstacles = YouTurnCreationService.ObstacleStamp(v.Boundary!);
        _drivenField = FieldStamp(v.Boundary!, v.HeadlandLine!);
        _drivenSettings = v.SettingsStamp;
        _logger.LogInformation("[HeadlandWay] Driving the way through the headland to pass {Pass}", GuidanceStep.PassName(way.Pass));
        return new Outcome(Action.Start, way);
    }

    /// <summary>How far a way that has left the tractor's pass is driven before its path is cut behind
    /// the tractor (m), and how much of it is left behind then (m).</summary>
    private const double CutEvery = 10.0, CutKeep = 3.0;

    /// <summary>How far ahead of the last point the tractor was at it is looked for (m): further than it
    /// goes in a cycle, shorter than a loop of the way at the tightest radius.</summary>
    private const double ProgressWindow = 8.0;

    /// <summary>
    /// The tractor followed along the way (<see cref="_progress"/>, looked for only a little ahead of
    /// where it was), and whether it has gone <see cref="CutEvery"/> m past the path's first point
    /// (<see cref="CutKeep"/> m left behind it the last time it was cut).
    /// </summary>
    private bool GoneOn(Vec3 pivot)
    {
        var path = _driven!.Path;
        double best = double.MaxValue, walked = 0;
        int at = _progress;
        for (int i = _progress; i < path.Count && walked <= ProgressWindow; i++)
        {
            if (i > _progress) walked += GeometryMath.Distance(path[i - 1], path[i]);
            double d = GeometryMath.DistanceSquared(pivot, path[i]);
            if (d < best) { best = d; at = i; }
        }
        _progress = at;
        double behind = 0;
        for (int i = 1; i <= _progress && behind <= CutEvery + CutKeep; i++) behind += GeometryMath.Distance(path[i - 1], path[i]);
        return behind > CutEvery + CutKeep;
    }

    /// <summary>
    /// The way's path from <see cref="CutKeep"/> m behind the point the tractor is at (fork only). The
    /// follower steers to the nearest point of its path, and a way can come back over itself: back along
    /// a pass already worked (phase 2b), it runs out along the tractor's pass and back down it. Left
    /// whole, the way's start and the pass before it lay under the tractor coming back, the follower took
    /// them, and with the goal behind it steered straight on: 4 m off the pass, across the fence (the
    /// pipeline tests' bay, the way offered 70 m before the end of the pass). A new list each time: the
    /// screens read the one the cycle gave them.
    /// </summary>
    private HeadlandWayFound CutBehind(HeadlandWayFound way)
    {
        int from = _progress;
        double back = 0;
        while (from > 0 && back < CutKeep)
        {
            back += GeometryMath.Distance(way.Path[from - 1], way.Path[from]);
            from--;
        }
        if (from == 0) return way;
        _progress -= from;
        _drivenCut += from;
        _driven = way with
        {
            Path = way.Path.GetRange(from, way.Path.Count - from),
            PrefixCount = Math.Max(0, way.PrefixCount - from),
            OnPassFrom = Math.Max(0, way.OnPassFrom - from),
        };
        return _driven;
    }

    /// <summary>The way from where the crop ends on the tractor's pass (<see cref="HeadlandWayFound.ExitToStart"/> before its start).</summary>
    private static List<Vec3> FromCropEnd(HeadlandWayFound way)
    {
        var start = way.Path[way.PrefixCount];
        int from = way.PrefixCount;
        while (from > 0 && Along(way.Path[from - 1], start) >= -way.ExitToStart - 0.05) from--;
        return way.Path.GetRange(from, way.Path.Count - from);
    }

    private void Reset()
    {
        _cancel?.Cancel();
        _cancel = null; // the search's task holds its token; it ends on it
        _search = null;
        _found = null;
        _foundDrawn = null;
        _offerShown = null;
        _phase = Phase.Idle;
        _lookedAt = null;
    }

    /// <summary>The same end of the same pass: what a search's answer is kept for.</summary>
    private static bool SameEnd(Key a, Key b) => a.Pass == b.Pass && a.SameWay == b.SameWay && ReferenceEquals(a.Track, b.Track);

    /// <summary>The same blocked obstacles as those last seen, one by one.</summary>
    private static bool SameObstacles(IReadOnlyList<int> now, ReadOnlySpan<int> seen)
    {
        if (now.Count != seen.Length) return false;
        for (int i = 0; i < seen.Length; i++)
            if (now[i] != seen[i]) return false;
        return true;
    }

    /// <summary>How far the pivot is past <paramref name="start"/> along its heading (m; negative before it).</summary>
    internal static double Along(Vec3 pivot, Vec3 start) =>
        (pivot.Easting - start.Easting) * Math.Sin(start.Heading) + (pivot.Northing - start.Northing) * Math.Cos(start.Heading);

    /// <summary>The field as the way sees it: the fence, the obstacles and the headland line, every point of the
    /// line in its order to the millimetre. A sum of the points weighted by their place gave two lines the same
    /// stamp when an edit moved two points by amounts that cancel in it, and a way checked on the old line was
    /// driven on (Sourcery on fork #486); mixed value by value (an FNV-1a mix on 64 bits), two lines share a stamp
    /// only by chance. Nothing allocated: the cycle asks for it on every fix.</summary>
    internal static long FieldStamp(Boundary boundary, List<Vec3> headlandLine)
    {
        const ulong Prime = 1099511628211UL;
        ulong h = 14695981039346656037UL;
        static ulong Mix(ulong h, long v) => (h ^ (ulong)v) * Prime;
        h = Mix(h, YouTurnCreationService.ObstacleStamp(boundary));
        h = Mix(h, boundary.OuterBoundary?.OutlineStamp ?? 0);
        h = Mix(h, boundary.OuterBoundary?.IsHard == true ? 1 : 0);
        h = Mix(h, headlandLine.Count);
        for (int i = 0; i < headlandLine.Count; i++)
        {
            h = Mix(h, (long)Math.Round(headlandLine[i].Easting * 1000));
            h = Mix(h, (long)Math.Round(headlandLine[i].Northing * 1000));
        }
        return (long)h;
    }

    /// <summary>Told once when no way through the headland is found.</summary>
    public const string NoWayNotice = "No way through the headland to a pass still to do - AutoSteer stops at the end of the pass";

    /// <summary>AutoSteer goes off with this when an obstacle changes under the way being driven.</summary>
    public const string ObstaclesChangedReason = "AutoSteer off: the obstacles changed under the way through the headland. Steer by hand.";

    /// <summary>AutoSteer goes off with this when the fence, the headland line or the settings the way was
    /// found for change while it is driven.</summary>
    public const string FieldChangedReason = "AutoSteer off: the boundary, the headland or the settings changed under the way through the headland. Steer by hand.";

    /// <summary>AutoSteer goes off with this when the way through the headland is switched off (U-turn tab ›
    /// Dead end) while it is driven.</summary>
    public const string SwitchedOffReason = "AutoSteer off: the way through the headland was switched off under it. Steer by hand.";

    /// <summary>AutoSteer goes off with this when the job's worked area is cleared or replaced while the way is
    /// driven and the way no longer keeps to the headland and the ground worked.</summary>
    public const string WorkedChangedReason = "AutoSteer off: the job's worked area changed under the way through the headland. Steer by hand.";
}
