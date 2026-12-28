// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.AutoSteer;

/// <summary>Where a run of the tractor's roll zero by turning round was started (fork only), which says where its zero is
/// saved.</summary>
public enum TractorRollTurnPlace : byte
{
    /// <summary>None under way.</summary>
    None = 0,
    /// <summary>The steer wizard's Roll step: a zero kept is saved when the wizard ends, as its <i>Zero Roll</i>'s.</summary>
    SteerWizard = 1,
    /// <summary>The Tractor Roll Zero card, opened from Tools › Roll Correction and Vehicle › Roll: a zero kept is saved at
    /// once, as their <i>Zero Roll</i> and <i>Zero Now</i> save theirs.</summary>
    RollCard = 2,
}

/// <summary>What the steer wizard's Roll step and the Tractor Roll Zero card show of the tractor's roll zero by turning
/// round (<see cref="TractorRollTurnZeroService.View"/>, one object replaced whole).</summary>
/// <param name="Step">Where it is.</param>
/// <param name="FirstDeg">The first way's roll as sent (no invert, no zero); NaN before it is measured.</param>
/// <param name="SecondsLeft">The seconds of the way being measured still to go (0 when none is).</param>
/// <param name="Checks">The checks every fix of a way must pass, on the tractor's last fix, and the turn and the spot.</param>
/// <param name="OffRoundDeg">How far the tractor's heading is from the first way's turned round (+ right); NaN before the
/// first way is measured.</param>
/// <param name="AcrossM">Its rear axle's middle from the first way's, across the first way (+ right); NaN before.</param>
/// <param name="AlongM">The same, along the first way (+ ahead); NaN before.</param>
/// <param name="Place">Where the run under way was started; <see cref="TractorRollTurnPlace.None"/> with none.</param>
public sealed record TractorRollTurnView(RollTurnStep Step, double FirstDeg, double SecondsLeft, RollTurnChecks Checks,
    double OffRoundDeg, double AcrossM, double AlongM, TractorRollTurnPlace Place = TractorRollTurnPlace.None)
{
    /// <summary>Nothing started and nothing looked at (neither the Roll step nor the card shown).</summary>
    public static readonly TractorRollTurnView None = new(RollTurnStep.Idle, double.NaN, 0, RollTurnChecks.None,
        double.NaN, double.NaN, double.NaN);
}

/// <summary>What a run came to (<see cref="TractorRollTurnZeroService.Ended"/>): the rule's news, its words for the
/// operator and where the run was started (the card's words are a toast, the wizard's its step's).</summary>
public sealed record TractorRollTurnEnded(RollTurnNews News, string Say,
    TractorRollTurnPlace Place = TractorRollTurnPlace.SteerWizard);

/// <summary>
/// The tractor's roll zero with no level ground, in the steer wizard's Roll step (fork only). The step's <i>Zero Roll</i>
/// takes the roll read where the tractor stands as level, so a yard that looks level and is not puts its own tilt in the
/// zero: a tester's Maxxum, 8 Dec 2026, after the seed drill's zero by turning round (<c>ImplementGpsService</c>). The
/// same rule (<see cref="RollTurnZero"/>) measures the roll as the receiver sends it for 10 s standing still one way,
/// then again turned round: the receiver's or the IMU's mounting error reads the same both ways and the ground's roll
/// with one sign each way, so the zero is the mean of the two and half their difference is the ground's roll. A tractor's
/// front axle swings on its pin, so it is the rear wheels that go on the same marks, swapped: the spot compared is the
/// rear axle's middle, the antenna less <i>Antenna pivot distance</i> ahead of it and <i>Antenna offset</i> right of the
/// centre, within <see cref="RollTurnZero.MaxApartAcrossM"/> across and <see cref="RollTurnZero.TractorMaxApartAlongM"/> along. Every fix must be RTK fixed,
/// carry a roll (the sentence's own or a fresh one of the steer module's IMU, <see cref="GpsData.RollRead"/>) and a
/// heading, and stand still. The heading is the antennas' (a dual receiver); with one antenna (21 Dec 2026, the tester's
/// question: a single antenna and an IMU deserve it too) it is that of the last 3 m driven straight onto the marks, and
/// the IMU's own (<see cref="GpsData.ImuHeading"/>, a <c>$PANDA</c>'s or the steer module's) only shows the tractor went
/// straight and did not turn after (<see cref="RollTurnZero.Track"/>, given every fix heard, the step or the card shown
/// or not, so a drive made before either was opened counts).
/// <para>The roll a fix carries is calibrated by the parser (<c>if Invert roll, -r; then - Roll zero</c>); it is taken
/// back to the roll as sent with the settings the run started with, and the heading is the receiver's with the dual
/// heading offset added, as the heading fusion adds it standing still. Those settings, the antenna's place and the vehicle
/// profile in use are kept at the start: changed under a run (the step's <i>Invert roll</i> or <i>Zero Roll</i>, a profile
/// loaded), it stops. A zero kept goes into <c>Ahrs.RollZero</c>, the live setting the step's own zero writes, and is
/// saved with the vehicle profile when the wizard ends, as the step's is; every end with something measured is a
/// calibration record (<see cref="CalibrationKinds.RollZeroTurned"/>: both ways, the zero before and after, the ground's
/// roll, the turn and the spot, never the place). The step shows the checks, the turn and the spot as the drill's card
/// does (<see cref="View"/>).</para>
/// <para><b>Its own card</b> (12 Dec 2026; the same tester asked for it in Tools › Roll Correction too, and in Vehicle ›
/// Roll, beside their <i>Zero Roll</i> and <i>Zero Now</i>): both open the Tractor Roll Zero card, which runs the same
/// rule (<see cref="Begin(TractorRollTurnPlace)"/> with <see cref="TractorRollTurnPlace.RollCard"/>). The card open on the
/// screen in control says so about every second (<see cref="WatchCard"/>), and the fixes are looked at while the Roll
/// step or the card is shown; a run stops when the place it was started in goes (the step left, the card closed, or not
/// heard from for <see cref="CardWatchMs"/>), not when the other does. A zero kept by a run started on the card is saved
/// with the vehicle profile at once (<see cref="IConfigurationService.SaveProfiles"/>, as <i>Zero Now</i> saves), one
/// started in the wizard when the wizard ends; the wizard's step takes either into its own zero, so its end never puts
/// an older one back.</para>
/// <para><b>Thread.</b> The host loop runs the commands (<see cref="Watch"/>, <see cref="WatchCard"/>,
/// <see cref="CloseCard"/>, <see cref="Begin(TractorRollTurnPlace)"/>, <see cref="Second"/>, <see cref="Cancel"/>,
/// <see cref="ZeroNow"/>), its
/// 5 Hz look, the telling and the card's save (<see cref="Ended"/> is raised there, a zero kept is written
/// there, the record added there), each checked with <see cref="OwnerThread"/>. The tractor's fixes come on the thread
/// that receives the GPS (<see cref="IGpsService.GpsDataUpdated"/>): while the Roll step is shown each is given to the
/// rule there, so no fix of a way is missed. The rule, the last fix, the run's settings and the news waiting to be told
/// are under one lock (<c>_gate</c>); news found on the receive thread waits there and is told on the host loop (one post
/// at a time), and every command tells what waits first, so a zero kept is never lost behind a Cancel. <see cref="View"/>
/// is one object replaced whole by the host loop, read by the web server's threads. Who watches (the step, the card's
/// time) is the host loop's alone. <see cref="Stop"/> may be called
/// from any thread: it ends a run on the host loop and waits for it.</para>
/// </summary>
public sealed class TractorRollTurnZeroService
{
    /// <summary>How often the host loop looks: a GPS gone silent, the second way not measured in time, the settings
    /// changed, and the view.</summary>
    public static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>The last fix is heard while it is newer than this (ms): the card's first check.</summary>
    public const long HeardMs = 2_000;
    /// <summary>The Tractor Roll Zero card is taken as open this long (ms) after its screen last said so (it says so about
    /// every second): a screen gone without closing it (its link lost, the tablet asleep) stops a run started on it.</summary>
    public const long CardWatchMs = 5_000;
    /// <summary>Zero Roll and Zero Now take the ground where the tractor stands as level from the rolls the tractor's GPS
    /// fixes carried as sent in this last stretch (<see cref="TryLevelRoll"/>), never from the roll the screen shows: a
    /// press with none heard in it (the GPS or the IMU silent, no roll yet) is refused.</summary>
    public const long LevelRollWindowMs = 1_000;
    /// <summary>The rolls kept for <see cref="TryLevelRoll"/> are added up by when they were measured, in stretches this
    /// long (ms): the whole last second is there whatever the fix rate (Sourcery on fork #674: one roll a place, 32 and
    /// then 128 kept less than the second at a higher rate), to within one stretch at its old end.</summary>
    internal const long LevelRollStretchMs = 10;
    /// <summary>How many stretches of <see cref="LevelRollStretchMs"/> are kept: more than the last second and one more.</summary>
    internal const int LevelRollStretches = 128;

    private const double MpsToKmh = 3.6;

    private readonly IGpsService _gps;
    private readonly ConfigurationStore _store;
    private readonly IUiDispatcher _host;
    private readonly IUiTimer _timer;
    private readonly ILogger<TractorRollTurnZeroService> _logger;
    private readonly IConfigurationService? _config;   // saves a zero the card keeps; none: kept until AgOpenWeb closes

    private readonly object _gate = new();   // what follows, to the view
    private readonly RollTurnZero _rule = new(RollTurnZero.TractorMaxApartAlongM);
    private readonly Queue<(RollTurnNews News, Run Run, string? StoppedBy)> _news = new();
    private RollTurnFix _live;                // the tractor's last fix, for the card
    private long _liveMs;
    private bool _hasLive;
    private long _watchFromMs = long.MinValue;   // when looking last started or stopped: a fix heard before is not the tractor's now
    private Run? _run;                        // the settings the run started with; null while none is under way
    private bool _closed;                     // AgOpenWeb's stop has ended it: nothing more is told or recorded
    private volatile bool _watching;          // the Roll step or the card is shown: the fixes are looked at
    private bool _wizardWatches;              // host loop: the Roll step is shown
    private long _cardUntilMs;                // the card is taken as open until then: written by the host loop under the gate (OnFix reads it)
    private bool _cardWatches;                // host loop: the card was open at the last look
    private int _tellPosted;                  // 1 while a post to tell what waits has not run
    private readonly object _rollsGate = new();   // the last fixes' rolls as sent: the receive thread adds, the host loop reads
    private readonly long[] _rollsStretch = new long[LevelRollStretches];   // the stretch each place holds (its start / StretchMs)
    private readonly double[] _rollsSum = new double[LevelRollStretches];   // the rolls as sent measured in it, added up
    private readonly int[] _rollsCount = new int[LevelRollStretches];       // and how many (0: the place is empty)
    private bool _started;
    private TractorRollTurnView _view = TractorRollTurnView.None;

    // The settings a run takes each fix back to the roll as sent with, and puts on both ways: changed under it, it stops.
    // The antenna's height is kept for the record only.
    // Where it was started is kept with it (not compared).
    private sealed record Run(double ZeroBefore, bool Invert, double AheadM, double RightM, double DualOffsetDeg,
        string Vehicle, double HeightM, TractorRollTurnPlace Place);

    /// <param name="config">Saves the vehicle profile when a run started on the card keeps a zero (the backend's); none
    /// (a test's own), the zero is in use until AgOpenWeb closes and the operator is told so.</param>
    public TractorRollTurnZeroService(IGpsService gps, ConfigurationStore store, IUiDispatcher host,
        IUiTimerFactory timers, ILogger<TractorRollTurnZeroService> logger, IConfigurationService? config = null)
    {
        _gps = gps;
        _store = store;
        _host = host;
        _logger = logger;
        _config = config;
        _timer = timers.Create();
        _timer.Interval = LookInterval;
        _timer.Tick += (_, _) => Look();
    }

    /// <summary>The monotonic clock (ms) the fixes' arrival and the waits are measured on; the tests set it.</summary>
    internal Func<long> NowMs { get; set; } = () => Environment.TickCount64;

    /// <summary>What a run came to, or the first way measured (host loop): the step shows the words, and takes a zero kept
    /// into its own setting; the card's are a toast (<see cref="TractorRollTurnEnded.Place"/>).</summary>
    public event Action<TractorRollTurnEnded>? Ended;

    /// <summary>Tools › Roll Correction's <i>Zero Roll</i> or Vehicle › Roll's <i>Zero Now</i> set a new zero (host loop,
    /// <see cref="ZeroNow"/>): the steer wizard's Roll step, shown, takes it into its own setting, as it takes a zero kept
    /// by turning round, so leaving the step never puts its older zero back (Sourcery on fork #674).</summary>
    public event Action<double>? ZeroNowSet;

    /// <summary>What the Roll step and the card show (any thread).</summary>
    public TractorRollTurnView View => Volatile.Read(ref _view);

    /// <summary>A run is under way, or what it came to waits to be told (any thread): the step's <i>Zero Roll</i> waits.
    /// A run's last fix ends it on the receive thread and its zero is told on the host loop after; until then it is
    /// under way, or a Zero Roll pressed between the two was put over by the zero told (Sourcery on fork #656).</summary>
    public bool UnderWay
    {
        get { lock (_gate) return _rule.Step != RollTurnStep.Idle || _news.Count > 0; }
    }

    /// <summary>Tells what waits now (host loop), as every command does first: the step's <i>Zero Roll</i> calls it before
    /// it looks at <see cref="UnderWay"/>. True when something was told; <paramref name="zeroKept"/> true when what was told
    /// kept a zero (a refusal, a stop or the 30 minutes over keep none: a Zero Roll pressed then still sets its own; Sourcery
    /// on fork #674).</summary>
    public bool Deliver(out bool zeroKept)
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        bool told = TellWaiting(out zeroKept);
        if (told) PublishView(NowMs());
        return told;
    }

    /// <summary>Follows the tractor's GPS and starts the 5 Hz look (<c>WebBackend.StartServices</c>).</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _gps.GpsDataUpdated += OnGpsData;
        _timer.Start();
    }

    /// <summary>The backend going (<c>WebBackend.StopServices</c>, before the calibration history stops, from any thread):
    /// a run under way ends as stopped with its record, on the host loop, waited for up to <paramref name="wait"/>; after
    /// that nothing more is told or recorded, so no record comes after the history stopped (it would go to a next backend,
    /// and a desktop's exit has none). An end the host loop had not begun when the wait ran out never runs; one it had
    /// begun is waited for up to as long again, so its record goes in before the history stops (Sourcery on fork #656, as
    /// the implement's, <c>ImplementGpsService.EndRollZeroTurn</c>). A run left so keeps the zero as it was; what it had
    /// measured is in the log.</summary>
    public void Stop(TimeSpan wait)
    {
        if (!_started) return;
        _started = false;
        _gps.GpsDataUpdated -= OnGpsData;
        int claim = 0;   // 1: the end runs, 2: the stop went on without it (whichever comes first)
        void End()
        {
            if (Interlocked.CompareExchange(ref claim, 1, 0) != 0 || Closed) return;
            CancelRun("AgOpenWeb closed", null);
            _watching = false;
            _timer.Stop();
            Close();
        }
        if (_host.CheckAccess()) { End(); return; }
        try
        {
            var end = _host.InvokeAsync(End);
            if (end.Wait(wait)) return;
            if (Interlocked.CompareExchange(ref claim, 2, 0) == 0)
            {
                CloseLeft($"was not ended within {wait.TotalSeconds:F0} s of the stop: left with no record");
                return;
            }
            // it began just as the wait ran out: waited for up to as long again; bounded, so the backend's stop goes on
            if (end.Wait(wait)) return;
            CloseLeft($"began to end at the stop and had not ended {wait.TotalSeconds:F0} s later: its record may be in no file");
        }
        catch (AggregateException ex)
        {   // the host loop gone: the backend's stop goes on
            _logger.LogWarning(ex.InnerException, "[Steer wizard] The roll zero by turning round was not ended at the stop");
            CloseLeft("was not ended at the stop");
        }
    }

    // The stop going on without the end (any thread): nothing more is told or recorded, and what was measured goes to the
    // log (Renato's rule: a value thrown away is measured again).
    private void CloseLeft(string what)
    {
        RollTurnWay? first;
        RollTurnStep step;
        lock (_gate)
        {
            _closed = true;
            first = _rule.First;
            step = _rule.Step;
        }
        _logger.LogWarning("[Steer wizard] The roll zero by turning round {What} ({Step}; first way {R}° as sent, sd {Sd}°, {N} fixes, heading {H}°)",
            what, step, F(first?.RollDeg ?? double.NaN, 2), F(first?.SdDeg ?? double.NaN, 3), first?.Count ?? 0,
            F(first?.HeadingDeg ?? double.NaN, 1));
    }

    private bool Closed
    {
        get { lock (_gate) return _closed; }
    }

    private void Close()
    {
        lock (_gate) _closed = true;
    }

    /// <summary>The Roll step shown (true) or left (false), on the host loop: the fixes are looked at while it (or the
    /// card) is shown, and leaving it stops a run started there (what was found before is told first).</summary>
    public void Watch(bool on)
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        _wizardWatches = on;
        if (!on) CancelRun("the Roll step was left", TractorRollTurnPlace.SteerWizard);
        UpdateWatching(NowMs(), fresh: true);
    }

    /// <summary>The Tractor Roll Zero card is open on the screen in control (said about every second while it is), on the
    /// host loop: the fixes are looked at for <see cref="CardWatchMs"/> from now.</summary>
    public void WatchCard()
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        long now = NowMs();
        // the lease before is looked at first: a watch that comes after CardWatchMs without one (a screen held up, then
        // back) stops a run started on the card before it opens the card again (Sourcery on fork #674)
        if (_cardWatches && _cardUntilMs <= now) UpdateWatching(now);
        lock (_gate) _cardUntilMs = now + CardWatchMs;
        UpdateWatching(now);
    }

    /// <summary>The card closed (its Back or ✕, another panel opened), on the host loop: a run started on it stops (what
    /// was found before is told first).</summary>
    public void CloseCard()
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        lock (_gate) _cardUntilMs = 0;
        UpdateWatching(NowMs());
    }

    // Who watches now (host loop): the card not heard from for CardWatchMs is closed, which stops a run started on it;
    // the fixes are looked at while the step or the card is shown. The last fix is forgotten when looking starts or stops,
    // or with fresh (the step shown or left), so a fix from before is not shown as the tractor's now.
    private void UpdateWatching(long now, bool fresh = false)
    {
        bool card = _cardUntilMs > now;
        if (_cardWatches && !card)
        {
            _cardWatches = false;
            CancelRun("the roll zero card was closed", TractorRollTurnPlace.RollCard);
        }
        _cardWatches = card;
        bool on = (_wizardWatches || card) && !Closed;
        if (fresh || on != _watching)
            lock (_gate)
            {
                _hasLive = false;
                _watchFromMs = now;   // a fix heard before now, still on its way in, is let go (OnFix)
            }
        _watching = on;
        PublishView(now);
    }

    /// <summary>The first way measured from now (the step's <i>Zero by turning round</i>), on the host loop: what to tell
    /// the operator. A run under way is not started again.</summary>
    public string Begin() => Begin(TractorRollTurnPlace.SteerWizard);

    /// <summary>The first way measured from now, by the steer wizard's Roll step or the card (<paramref name="place"/>,
    /// shown: where its zero is saved), on the host loop: what to tell the operator. A run under way is not started
    /// again. Any other place (<see cref="TractorRollTurnPlace.None"/>, a number no place has) is a caller's mistake and
    /// throws: taken for the wizard's, its run was let go by neither place (Sourcery on fork #674).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="place"/> is neither the steer wizard nor the
    /// card.</exception>
    public string Begin(TractorRollTurnPlace place)
    {
        if (place is not (TractorRollTurnPlace.SteerWizard or TractorRollTurnPlace.RollCard))
            throw new ArgumentOutOfRangeException(nameof(place), place, "A run is started by the steer wizard or the card.");
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        TellWaiting();
        long now = NowMs();
        if (_cardWatches && _cardUntilMs <= now) UpdateWatching(now);
        bool card = place == TractorRollTurnPlace.RollCard;
        Run run;
        lock (_gate)
        {
            if (_closed) return "AgOpenWeb is closing: the roll zero by turning round is not started.";
            if (card ? !_cardWatches : !_wizardWatches)
                return card ? "Open the Tractor Roll Zero card to zero by turning round." : "Open the Roll step to zero by turning round.";
            if (_rule.Step != RollTurnStep.Idle)
                return "Zero by turning round is under way" + (_run is { } under && under.Place != place
                    ? under.Place == TractorRollTurnPlace.SteerWizard ? " in the steer wizard" : " on the Tractor Roll Zero card" : "")
                    + ": Cancel it to start again.";
            _run = run = Current(place);
            _rule.Begin(now);
        }
        _logger.LogInformation("[{Where}] Roll zero by turning round: measuring the first way ({S} s; roll zero {Z}°, invert {I}, antenna {A} m ahead, {R} m right)",
            Where(place), RollTurnZero.MeasureMs / 1000, F(run.ZeroBefore, 2), run.Invert, F(run.AheadM, 2), F(run.RightM, 2));
        PublishView(now);
        return $"Measuring the first way ({RollTurnZero.MeasureMs / 1000} s): keep still.";
    }

    /// <summary>The second way measured from now (the tractor turned round with its rear wheels on the same marks), on
    /// the host loop: what to tell the operator, or null when nothing is to be said (not waiting for the second way, or
    /// the wait over: <see cref="Ended"/> says so).</summary>
    public string? Second()
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        TellWaiting();
        long now = NowMs();
        if (_cardWatches && _cardUntilMs <= now) UpdateWatching(now);   // the card not heard from: closed, as for Begin
        bool started;
        lock (_gate)
        {
            // the 30 minutes over before the look saw it: started again, not measured from an old first way
            if (_run is { } run && _rule.Look(now) is { } looked)
            {
                _news.Enqueue((looked, run, null));
                if (_rule.Step == RollTurnStep.Idle) _run = null;
            }
            started = _rule.Second(now);
        }
        TellWaiting();
        if (!started) return null;
        _logger.LogInformation("[{Where}] Roll zero by turning round: measuring the second way ({S} s)",
            Where(RunPlace()), RollTurnZero.MeasureMs / 1000);
        PublishView(now);
        return $"Measuring the second way ({RollTurnZero.MeasureMs / 1000} s): keep still.";
    }

    /// <summary>Stops a run (the step's or the card's Cancel, wherever it was started), on the host loop; told by
    /// <see cref="Ended"/>.</summary>
    public void Cancel()
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        CancelRun(null, null);
    }

    /// <summary>Tools › Roll Correction's <i>Zero Roll</i> and Vehicle › Roll's <i>Zero Now</i> (<c>roll.zeroCalibrate</c>),
    /// on the host loop: the ground where the tractor stands taken as level, the roll zero set to the roll the tractor's
    /// fixes carried as sent in the last second (<see cref="TryLevelRoll"/>, with <i>Invert roll</i> as set now), saved
    /// with the vehicle profile. Fork: the zero is worked out from the roll as sent, not added to the one before from the
    /// roll the screen shows (official's), so a double tap, a command sent again, a roll the screen read with the zero or
    /// <i>Invert roll</i> before a change, or a fix calibrated with the settings before it all give the same zero, never one
    /// added twice; and a press with no roll heard in the last second (the GPS or the IMU silent, none yet) is refused
    /// (Sourcery on fork #674). A zero by turning round found by its last fix and not yet told is told first (the
    /// operator's last word), and one under way is not put over (its end would put its own zero over this one): nothing is
    /// changed then, as the steer wizard's Zero Roll waits; its calibration record is kept (every value a calibration
    /// measures); and it says when the zero was not saved (a newer build's vehicle profile, a save that failed). What the
    /// operator is told (a toast), or null: a save that worked says nothing, as before. Here, not in the wiring: commands
    /// stay thin (CONTRIBUTING.md).</summary>
    public string? ZeroNow()
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        Deliver(out bool kept);
        // still under way after what waited was told (its first way measured): said, never left without a word (Sourcery
        // on fork #674: the first way told, Zero Now did nothing and said nothing)
        if (UnderWay) return "Zero by turning round is under way: Cancel it first.";
        // a zero kept by turning round, told by its own words (the card's toast, the wizard's step), is not put over; a
        // refusal or a stop told first keeps none, and the zero asked for is set after it (Sourcery on fork #674: it was
        // dropped then, with nothing said)
        if (kept) return null;
        if (!TryLevelRoll(out double sent, out int readings))
        {
            _logger.LogInformation("[Roll zero] Zero Now not taken: no roll heard from the GPS or the IMU in the last {Ms} ms",
                LevelRollWindowMs);
            return NoRollHeard;
        }
        string? say = ZeroAndSave(sent, readings);
        ZeroNowSet?.Invoke(_store.Ahrs.RollZero);
        return say;
    }

    /// <summary>What Zero Roll and Zero Now say when no roll was heard in the last second.</summary>
    public const string NoRollHeard = "No roll heard from the GPS or the IMU in the last second: the roll zero is not changed.";

    /// <summary>The roll zero that makes a roll sent as <paramref name="sentDeg"/> read 0° with <i>Invert roll</i> as
    /// <paramref name="invert"/> (the parser's: <c>(invert ? -sent : sent) - zero</c>).</summary>
    public static double LevelZero(double sentDeg, bool invert) => invert ? -sentDeg : sentDeg;

    /// <summary>The mean of the rolls the tractor's GPS fixes carried as sent (before <i>Invert roll</i> and the roll zero,
    /// <see cref="GpsData.RollSent"/>) heard in the last <see cref="LevelRollWindowMs"/>, and how many; false with none
    /// (the GPS or the IMU silent, no roll read yet). Any thread; Zero Roll's and Zero Now's level (fork only).</summary>
    public bool TryLevelRoll(out double sentDeg, out int readings)
    {
        double sum = 0;
        readings = 0;
        lock (_rollsGate)
        {
            // the clock read once the gate is held, and each roll kept judged on its own: they are kept in the order
            // their fixes came, which is not the order they were measured in (a module's roll carried by the fixes after
            // it), and a clock read before a wait for the gate is older than what was added meanwhile (Sourcery on fork
            // #674: the first one out of the second ended the look)
            long now = NowMs();
            for (int i = 0; i < LevelRollStretches; i++)
            {
                if (_rollsCount[i] == 0) continue;
                long start = _rollsStretch[i] * LevelRollStretchMs;
                // a stretch counts when every roll in it is under a second old: the second, to a stretch at its old end
                if (start > now || now - start >= LevelRollWindowMs) continue;
                sum += _rollsSum[i];
                readings += _rollsCount[i];
            }
        }
        sentDeg = readings > 0 ? sum / readings : double.NaN;
        return readings > 0;
    }

    // A fix's roll as sent kept, by when it was measured (the thread that receives it): when the fix was heard, less
    // how old its roll was then (a steer module's or an IMU module's roll is carried by every fix for up to
    // AutoSteerService.ImuRollStaleMs, a second; stamped as heard, one almost two seconds old was in the last second:
    // Sourcery on fork #674). Added into the stretch it was measured in; a place that held an older stretch is that
    // one's now, and a roll older than the stretch its place holds (more than the places' span) is let go.
    private void KeepRollSent(GpsData d, long nowMs)
    {
        if (!d.RollRead || !double.IsFinite(d.RollSent)) return;
        long measuredMs = nowMs - Math.Max(0, d.RollSentAgeMs);
        long stretch = Math.DivRem(measuredMs, LevelRollStretchMs, out long rest);
        if (rest < 0) stretch--;   // the stretch below, for a time before 0 (a clock the tests set)
        int place = (int)(((stretch % LevelRollStretches) + LevelRollStretches) % LevelRollStretches);
        lock (_rollsGate)
        {
            if (_rollsCount[place] > 0 && _rollsStretch[place] > stretch) return;
            if (_rollsCount[place] == 0 || _rollsStretch[place] != stretch)
            {
                _rollsStretch[place] = stretch;
                _rollsSum[place] = 0;
                _rollsCount[place] = 0;
            }
            _rollsSum[place] += d.RollSent;
            _rollsCount[place]++;
        }
    }

    // Zero Now itself (host loop): the zero that makes the roll as sent read 0°, the settings marked changed, its
    // calibration record kept (the roll as it read with the zero before, and the roll as sent it came from), the vehicle
    // profile saved; what the operator is told, or null when it was saved.
    private string? ZeroAndSave(double sentDeg, int readings)
    {
        var store = _store;
        double before = store.Ahrs.RollZero;
        double rollRead = LevelZero(sentDeg, store.Ahrs.IsRollInvert) - before;
        store.Ahrs.RollZero = before + rollRead;
        store.MarkChanged();   // left so when the vehicle profile is not written (SaveProfiles clears it when it is)
        store.Calibrations.Add(ZeroNowRecord(rollRead, before, store.Ahrs.RollZero, store.Ahrs.IsRollInvert)
            .Value("rollSentDeg", sentDeg)
            .Value("readings", readings));
        _logger.LogInformation("[Roll zero] Zero Now: the roll read {Roll}° (sent {Sent}°, {Readings} fixes), Roll zero {Before} -> {After}",
            F(rollRead, 2), F(sentDeg, 2), readings, F(before, 2), F(store.Ahrs.RollZero, 2));
        var (saved, why) = SaveVehicleProfile(store, _config, _logger, "Roll zero");
        return saved switch
        {
            Saved.Yes => null,
            Saved.NoService => "Roll zero set, not saved: it is in use until AgOpenWeb closes; save the vehicle profile to keep it.",
            Saved.NewerFormat => "Roll zero set, not saved: the vehicle profile was written by a newer AgOpenWeb, which this one leaves as it is. It is in use until AgOpenWeb closes.",
            Saved.VehicleOnly => "Roll zero saved with the vehicle profile (the tool profile or the AutoSteer settings could not be saved: " + why + ").",
            _ => "Roll zero set, not saved (" + why + "): it is in use until AgOpenWeb closes; save the vehicle profile.",
        };
    }

    /// <summary>The calibration record of Tools › Roll Correction's <i>Zero Roll</i> and Vehicle › Roll's <i>Zero Now</i>
    /// (fork only: every value a calibration measures is kept), as the steer wizard's Zero Roll records it.</summary>
    internal static CalibrationRecord ZeroNowRecord(double rollRead, double before, double after, bool invert)
        => new CalibrationRecord(CalibrationKinds.RollZero, CalibrationOutcomes.Set,
                string.Create(CultureInfo.InvariantCulture,
                    $"Level set by Zero Now: the roll read {rollRead:F2}°, Roll zero {before:F2} -> {after:F2}."))
            .Value("rollReadDeg", rollRead)
            .Value("rollZeroBefore", before)
            .Value("rollZero", after)
            .Value("invertRoll", invert);

    // Stops the run under way, if it was started in `place` (any with null).
    private void CancelRun(string? why, TractorRollTurnPlace? place)
    {
        TellWaiting();   // a zero found before the stop is kept, not lost behind it
        lock (_gate)
        {
            if (_run is not { } run || (place is { } p && run.Place != p)) return;
            if (_rule.Cancel() is { } news) _news.Enqueue((news, run, why));
            _run = null;
        }
        TellWaiting();
        PublishView(NowMs());
    }

    // Where the run under way was started (None with none).
    private TractorRollTurnPlace RunPlace()
    {
        lock (_gate) return _run?.Place ?? TractorRollTurnPlace.None;
    }

    // The log's tag for a place.
    private static string Where(TractorRollTurnPlace place) =>
        place == TractorRollTurnPlace.RollCard ? "Tractor roll zero" : "Steer wizard";

    private void OnGpsData(object? sender, GpsData data)
    {
        long now = NowMs();
        KeepRollSent(data, now);
        TrackDrive(data, now);
        if (_watching) OnFix(data, now);
    }

    /// <summary>Every fix of the tractor's GPS heard at <paramref name="nowMs"/>, on the thread that receives it (the tests
    /// call it): the drive onto the marks a way with one antenna takes its heading from (<see cref="RollTurnZero.Track"/>),
    /// kept whether the step or the card is shown or not.</summary>
    internal void TrackDrive(GpsData data, long nowMs)
    {
        lock (_gate)
        {
            if (_closed) return;
            _rule.Track(FixOf(data, 0), nowMs);   // the dual heading offset: a fix with the antennas' heading starts the drive again
        }
    }

    /// <summary>A fix of the tractor's GPS heard at <paramref name="nowMs"/>, on the thread that receives it (the tests
    /// call it): given to the rule while the Roll step is shown, and kept for the card.</summary>
    internal void OnFix(GpsData data, long nowMs)
    {
        if (!_watching) return;
        bool news;
        lock (_gate)
        {
            // looked at again under the gate: a fix heard before the card or the step was shown again (its thread held up
            // between the look above and here) is let go, so it is never shown as the tractor's now; the rule takes no fix
            // heard before its way's press either (RollTurnZero.Add; Sourcery on fork #674)
            if (_closed || !_watching || nowMs < _watchFromMs) return;
            news = StopIfSettingsChanged();
            var run = _run ?? Current(TractorRollTurnPlace.None);   // none under way: the settings in use, for the card
            _live = FixOf(data, run.DualOffsetDeg);
            _liveMs = nowMs;
            _hasLive = true;
            // a run started on the card goes on only while the card is taken as open: one not heard from for CardWatchMs
            // takes no more fixes, so none ends it with a zero kept and saved before the host loop's look stops it
            // (Sourcery on fork #674: up to a look's 200 ms, more with the host loop held up)
            bool cardGone = _run is { Place: TractorRollTurnPlace.RollCard } && nowMs >= _cardUntilMs;
            if (_run != null && !cardGone && _rule.Add(_live, nowMs, run.RightM, run.Invert, run.AheadM) is { } found)
            {
                _news.Enqueue((found, run, null));
                if (_rule.Step == RollTurnStep.Idle) _run = null;
                news = true;
            }
        }
        if (news) PostTell();
    }

    // The 5 Hz look, on the host loop: the settings changed, a GPS gone silent while a way is measured, the second way
    // not measured in time; then the view.
    private void Look()
    {
        long now = NowMs();
        if (_cardWatches && _cardUntilMs <= now) UpdateWatching(now);   // the card not heard from: closed
        if (!_watching) return;
        lock (_gate)
        {
            if (_closed) return;
            StopIfSettingsChanged();
            if (_run is { } run && _rule.Look(now) is { } news)
            {
                _news.Enqueue((news, run, null));
                if (_rule.Step == RollTurnStep.Idle) _run = null;
            }
        }
        TellWaiting();
        PublishView(now);
    }

    // The settings the run takes its fixes back with, or the profile it measures, changed under it: it stops. Under the
    // lock; true when it stopped.
    private bool StopIfSettingsChanged()
    {
        if (_run is not { } run) return false;
        if (Changed(run, Current(run.Place)) is not { } why) return false;
        if (_rule.Cancel() is { } news) _news.Enqueue((news, run, why));
        _run = null;
        return true;
    }

    // What changed from the run's settings to the ones in use, in words; null when nothing did.
    private static string? Changed(Run run, Run now) =>
        !string.Equals(now.Vehicle, run.Vehicle, StringComparison.Ordinal)
            ? $"another vehicle profile is in use ({(now.Vehicle.Length > 0 ? now.Vehicle : "none")})"
        : now.ZeroBefore != run.ZeroBefore || now.Invert != run.Invert ? "Invert roll or the roll zero was changed"
        : now.AheadM != run.AheadM || now.RightM != run.RightM || now.DualOffsetDeg != run.DualOffsetDeg
            ? "the antenna's place or the dual heading offset was changed"
        : null;

    private Run Current(TractorRollTurnPlace place)
    {
        var v = _store.Vehicle;
        return new Run(_store.Ahrs.RollZero, _store.Ahrs.IsRollInvert, v.AntennaPivot, v.AntennaOffset,
            _store.Connections.DualHeadingOffset, _store.ActiveVehicleProfileName ?? "", v.AntennaHeight, place);
    }

    // The rule's fix from the tractor's: its heading the receiver's with the dual heading offset added, or with one antenna
    // the IMU's as it came (its north is its own: it only shows the tractor did not turn; none without an IMU heading), its
    // roll as sent (GpsData.RollSent; none when not read). Taken back from the calibrated roll with
    // the run's settings, a fix calibrated with the settings before a change and heard after the run started was counted
    // as another roll (Sourcery on fork #674).
    private static RollTurnFix FixOf(GpsData d, double dualOffsetDeg)
    {
        var p = d.CurrentPosition;
        double heading = d.HasDualHeading ? Normalize(p.Heading + dualOffsetDeg)
            : d.ImuValid && double.IsFinite(d.ImuHeading) ? Normalize(d.ImuHeading) : double.NaN;
        double roll = d.RollRead && double.IsFinite(d.RollSent) ? d.RollSent : double.NaN;
        return new RollTurnFix(p.Latitude, p.Longitude, d.FixQuality, p.Speed * MpsToKmh, heading, d.HasDualHeading, roll);
    }

    private void PostTell()
    {
        if (Interlocked.Exchange(ref _tellPosted, 1) != 0) return;
        _host.Post(() =>
        {
            Volatile.Write(ref _tellPosted, 0);
            TellWaiting();
            PublishView(NowMs());
        });
    }

    // What waits, told in the order it was found (host loop); true when something was.
    private bool TellWaiting() => TellWaiting(out _);

    // As above; kept: what was told kept a zero.
    private bool TellWaiting(out bool kept)
    {
        OwnerThread.Assert(_host, "The tractor's roll zero by turning round");
        bool told = false;
        kept = false;
        while (true)
        {
            (RollTurnNews News, Run Run, string? StoppedBy) item;
            lock (_gate)
            {
                if (_closed || !_news.TryDequeue(out item)) return told;
            }
            kept |= Tell(item.News, item.Run, item.StoppedBy);
            told = true;
        }
    }

    private static string F(double v, int d) =>
        double.IsFinite(v) ? v.ToString("F" + d, CultureInfo.InvariantCulture) : "-";

    // What the run came to: a zero kept written to the live setting, the operator told, the log and the calibration
    // history given every value measured (Renato's rule: a value thrown away is measured again). Host loop; true when a
    // zero was kept.
    private bool Tell(RollTurnNews n, Run run, string? stoppedBy)
    {
        // A zero found by a run's last fix is told here after: a profile loaded, Invert roll or the zero changed between
        // the two, it was worked out with settings no longer in use, and is not kept (Sourcery on fork #656).
        if (n.End == RollTurnEnd.Kept && Changed(run, Current(run.Place)) is { } changed)
        {
            n = n with { End = RollTurnEnd.Cancelled };
            stoppedBy = changed;
        }
        string say, outcome;
        switch (n.End)
        {
            case RollTurnEnd.FirstWayDone:
                say = $"First way: the roll reads {F(n.First!.Value.RollDeg, 2)}° as sent. " + (n.First.Value.ByDrive
                    ? $"Drive off, turn round and drive the last {F(RollTurnZero.ApproachM, 0)} m straight forwards onto the marks with the rear wheels swapped (each wheel on the other's mark), stand still until the turn and the spot are green, and press Measure the second way."
                    : "Turn round and put the rear wheels on the marks, swapped (each wheel on the other's mark), stand still until the turn and the spot are green, and press Measure the second way.");
                _logger.LogInformation("[{Where}] Roll zero by turning round: first way {R}° as sent ({N} fixes, sd {Sd}°, heading {H}°)",
                    Where(run.Place), F(n.First.Value.RollDeg, 2), n.First.Value.Count, F(n.First.Value.SdDeg, 3), F(n.First.Value.HeadingDeg, 1));
                Ended?.Invoke(new TractorRollTurnEnded(n, say, run.Place));
                return false;   // the record is made when it ends, with this way in it
            case RollTurnEnd.Kept:
                say = $"Roll zero {F(n.ZeroDeg, 2)}° kept (was {F(run.ZeroBefore, 2)}°). The ground there tilts {F(n.GroundDeg, 1)}°."
                    + (run.Place == TractorRollTurnPlace.RollCard ? "" : " It is saved when the wizard ends.");
                outcome = CalibrationOutcomes.Set;
                break;
            case RollTurnEnd.Refused:
                // a first way refused starts again from the start; a second way, or the turn or the spot, keeps the first
                bool firstKept = n.First != null && n.Why != RollTurnZero.ZeroTooBig;
                say = "Roll zero by turning round: " + Why(n) + (n.Why == RollTurnZero.ZeroTooBig ? "."
                    : firstKept ? ". The first way is kept: put the tractor right and measure the second way again."
                    : ". Press Zero by turning round again.");
                outcome = CalibrationOutcomes.NotSet;
                break;
            case RollTurnEnd.Expired:
                say = "Roll zero by turning round: the second way was not measured within 30 minutes. Start again.";
                outcome = CalibrationOutcomes.Stopped;
                break;
            default:
                say = "Roll zero by turning round stopped" + (stoppedBy != null ? ": " + stoppedBy : "") + ". The zero is as it was.";
                outcome = CalibrationOutcomes.Stopped;
                break;
        }
        // nothing measured and nothing refused (a Cancel at once): nothing to record; a refusal is kept with what it
        // refused, its first fix too
        var rec = n.First != null || n.Partial is { Count: > 0 } || n.End == RollTurnEnd.Refused
            ? RecordOf(n, run, outcome, say) : null;
        lock (_gate)
        {   // the stop closes the history after this: a zero kept goes in with its record, or neither does (Sourcery on
            // fork #656: the zero was written before the record was looked at, and kept with none)
            if (_closed) return false;
            if (n.End == RollTurnEnd.Kept)
            {
                _store.Ahrs.RollZero = n.ZeroDeg;
                _store.MarkChanged();   // left so until a save writes the vehicle profile (the card's now, the wizard's at its end)
            }
            if (rec != null) _store.Calibrations.Add(rec);
        }
        // started on the card: saved now, as its Zero Roll and Vehicle › Roll's Zero Now save theirs (outside the gate: the
        // receive thread takes it for every fix, and a save writes files)
        if (n.End == RollTurnEnd.Kept && run.Place == TractorRollTurnPlace.RollCard) say += " " + SaveNow();
        _logger.LogInformation("[{Where}] {Say} First way {R1}° (sd {S1}, {N1} fixes, heading {H1}°), second way {R2}° (sd {S2}, {N2} fixes, heading {H2}°), turned {T}°, {A} m across, {L} m along",
            Where(run.Place), say, F(n.First?.RollDeg ?? double.NaN, 2), F(n.First?.SdDeg ?? double.NaN, 3), n.First?.Count ?? 0, F(n.First?.HeadingDeg ?? double.NaN, 1),
            F(n.Second?.RollDeg ?? double.NaN, 2), F(n.Second?.SdDeg ?? double.NaN, 3), n.Second?.Count ?? 0, F(n.Second?.HeadingDeg ?? double.NaN, 1),
            F(n.TurnDeg, 1), F(n.ApartAcrossM, 2), F(n.ApartAlongM, 2));
        Ended?.Invoke(new TractorRollTurnEnded(n, say, run.Place));
        return n.End == RollTurnEnd.Kept;
    }

    // The vehicle profile saved with the zero the card kept (host loop): what to tell the operator. A save that fails
    // leaves the zero in use until AgOpenWeb closes, and says so.
    private string SaveNow()
    {
        var (saved, why) = SaveVehicleProfile(_store, _config, _logger, "Tractor roll zero");
        return saved switch
        {
            Saved.Yes => "Saved with the vehicle profile.",
            Saved.NoService => "It is in use until AgOpenWeb closes: save the vehicle profile to keep it.",
            Saved.NewerFormat => "It was not saved: the vehicle profile was written by a newer AgOpenWeb, which this one leaves as it is. It is in use until AgOpenWeb closes.",
            Saved.VehicleOnly => "Saved with the vehicle profile (the tool profile or the AutoSteer settings could not be saved: " + why + ").",
            _ => "It could not be saved (" + why + "): it is in use until AgOpenWeb closes; save the vehicle profile.",
        };
    }

    private enum Saved { Yes, NoService, NewerFormat, VehicleOnly, Not }

    // The vehicle profile saved with a roll zero kept (host loop, as every profile save): whether it was written, and the
    // failure's words. A newer build's vehicle profile is never written by this one (Sourcery on fork #674: told as saved,
    // the zero was gone at the next start); a save that throws after the vehicle profile was written (the tool profile,
    // the AutoSteer settings) has the zero saved, and only that is said (told as lost, the operator saved it again); one
    // that throws after every save (a subscriber of the save's notice) has everything saved, and is said as a save.
    private static (Saved Saved, string? Why) SaveVehicleProfile(ConfigurationStore store, IConfigurationService? config,
        ILogger logger, string tag)
    {
        if (config == null) return (Saved.NoService, null);
        // this save's own answer, never what another save left where every save writes it (Sourcery on fork #674)
        var outcome = new ProfilesSaveOutcome();
        try
        {
            config.SaveProfiles(store.ActiveVehicleProfileName, store.ActiveToolProfileName, outcome);
            if (!outcome.VehicleProfileNotSaved) return (Saved.Yes, null);
            logger.LogWarning("[{Tag}] The roll zero was not saved: the vehicle profile '{Vehicle}' is of a newer AgOpenWeb's format, which this one leaves as it is",
                tag, store.ActiveVehicleProfileName);
            return (Saved.NewerFormat, null);
        }
        catch (Exception ex)
        {
            // past every save: a subscriber of the save's notice threw, nothing failed to be written (Sourcery on fork
            // #674: told as the tool profile or the AutoSteer settings not saved)
            if (outcome.ProfilesWritten)
            {
                logger.LogWarning(ex, "[{Tag}] The profiles were saved; something told of the save failed", tag);
                return (outcome.VehicleProfileNotSaved ? Saved.NewerFormat : Saved.Yes, null);
            }
            if (!outcome.VehicleProfileNotSaved)
            {
                logger.LogWarning(ex, "[{Tag}] The roll zero was saved with the vehicle profile; the tool profile or the AutoSteer settings were not saved", tag);
                return (Saved.VehicleOnly, WhyNotSaved(ex));
            }
            logger.LogWarning(ex, "[{Tag}] The vehicle profile was not saved with the roll zero", tag);
            return (Saved.Not, WhyNotSaved(ex));
        }
    }

    // What the screens are told of a save that failed: its kind, never the exception's own text, which can name the
    // data folder's path, and every screen hears a toast, an observer too; the whole exception is in the log (Sourcery
    // on fork #674).
    internal static string WhyNotSaved(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "no permission to write to the data folder",
        IOException => "the disk refused it",
        _ => "an error, written to the log",
    };

    private static CalibrationRecord RecordOf(RollTurnNews n, Run run, string outcome, string say)
    {
        // filed under the vehicle profile it started on (a run stops when another is loaded)
        var rec = new CalibrationRecord(CalibrationKinds.RollZeroTurned, outcome, say) { Vehicle = run.Vehicle };
        void Way(string name, RollTurnWay? w)
        {
            if (w is not { } v) return;
            rec.Value(name + "RollDeg", v.RollDeg).Value(name + "SdDeg", v.SdDeg).Value(name + "Count", v.Count)
                .Value(name + "HeadingDeg", v.HeadingDeg);
            // one antenna: the IMU's own heading, and the drive the way's heading was taken from
            if (double.IsFinite(v.ImuHeadingDeg)) rec.Value(name + "ImuHeadingDeg", v.ImuHeadingDeg);
            if (v.ByDrive) rec.Value(name + "DriveM", v.ApproachM).Value(name + "DriveImuStrayDeg", v.ApproachTurnDeg);
        }
        Way("firstWay", n.First);
        Way("secondWay", n.Second);
        Way("partial", n.Partial);   // a way refused or stopped: what it had taken by then
        rec.Value("zeroDeg", n.ZeroDeg).Value("groundRollDeg", n.GroundDeg).Value("turnDeg", n.TurnDeg)
            .Value("apartAcrossM", n.ApartAcrossM).Value("apartAlongM", n.ApartAlongM)
            .Value("zeroBeforeDeg", run.ZeroBefore).Value("rollInvert", run.Invert)
            .Value("antennaAheadM", run.AheadM).Value("antennaRightM", run.RightM).Value("antennaHeightM", run.HeightM)
            .Value("dualHeadingOffsetDeg", run.DualOffsetDeg)
            .Value("onTheCard", run.Place == TractorRollTurnPlace.RollCard)
            .Note(n.Why is { } why ? "Refused: " + why : "");
        return rec;
    }

    // a refusal in words (host text, English: Docs/TRANSLATIONS.md)
    private static string Why(RollTurnNews n) => n.Why switch
    {
        RollTurnZero.NotRtk => "the tractor's GPS is not RTK fixed",
        RollTurnZero.NoRoll => "the tractor's GPS sends no roll, and no IMU roll is heard",
        RollTurnZero.NoHeading => "the tractor's GPS sends neither the antennas' heading nor an IMU heading (one of them checks the turn round)",
        RollTurnZero.NoApproach => $"with one antenna, the last {F(RollTurnZero.ApproachM, 0)} m must be driven forwards onto the marks just before (RTK fixed, with the IMU's heading, within {RollTurnZero.ApproachMaxAgeMs / 60_000} minutes of the press)",
        RollTurnZero.NotStraight => $"with one antenna, the last {F(RollTurnZero.ApproachM, 0)} m onto the marks were not straight, or the tractor turned after them (the IMU turned more than {F(RollTurnZero.MaxApproachTurnDeg, 0)}°)",
        RollTurnZero.Moved => "the tractor moved",
        RollTurnZero.Silent => "the tractor's GPS went silent",
        RollTurnZero.TooFew => $"too few positions (fewer than {RollTurnZero.MinFixes} in {RollTurnZero.MeasureMs / 1000} s)",
        RollTurnZero.Unsteady => $"the roll wandered too much (sd {F(n.Partial?.SdDeg ?? double.NaN, 2)}°, over {F(RollTurnZero.MaxSdDeg, 1)}°)",
        RollTurnZero.NotTurned => $"not turned round ({F(n.TurnDeg, 0)}° between the two ways, not 180 ± {F(RollTurnZero.TurnToleranceDeg, 0)})",
        RollTurnZero.NotSamePlace => $"the rear wheels are not on the same marks ({F(n.ApartAcrossM, 2)} m across, {F(n.ApartAlongM, 2)} m along)",
        RollTurnZero.ZeroTooBig => $"the zero would be {F(n.ZeroDeg, 1)}°, over {F(RollTurnZero.MaxZeroDeg, 0)}°: check how the receiver or the IMU is mounted",
        _ => n.Why ?? "",
    };

    // The view (host loop): the step, the first way, the seconds to go, and the checks, turn and spot on the last fix,
    // with the run's settings while it is under way, and where it was started.
    private void PublishView(long now)
    {
        TractorRollTurnView view;
        lock (_gate)
        {
            if (!_watching || _closed) view = TractorRollTurnView.None;
            else
            {
                var run = _run ?? Current(TractorRollTurnPlace.None);
                var checks = _rule.Checks(_live, _hasLive && now - _liveMs < HeardMs, run.RightM, out var live, run.AheadM);
                view = new TractorRollTurnView(_rule.Step, _rule.First?.RollDeg ?? double.NaN, _rule.SecondsLeft, checks,
                    live?.OffRoundDeg ?? double.NaN, live?.AcrossM ?? double.NaN, live?.AlongM ?? double.NaN,
                    _run?.Place ?? TractorRollTurnPlace.None);
            }
        }
        Volatile.Write(ref _view, view);
    }

    private static double Normalize(double deg) => ((deg % 360) + 360) % 360;
}
