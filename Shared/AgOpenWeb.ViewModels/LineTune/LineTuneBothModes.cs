// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using AgOpenWeb.Models.Pipeline;

namespace AgOpenWeb.ViewModels.LineTune;

/// <summary>What the Tune on the Line panel runs: one way of steering tuned (<see cref="LineTuneRun"/>), or both
/// tuned and compared (<see cref="LineTuneBothModes"/>). Driven on the host loop, one GPS cycle at a time.</summary>
public interface ILineTuneSession
{
    LineTuneStage Stage { get; }
    bool Active { get; }
    /// <summary>The way measured now; once a value is found, the way it steers; ended with none, the operator's own.</summary>
    bool Stanley { get; }
    /// <summary>The run compares Pure Pursuit and Stanley.</summary>
    bool BothModes { get; }
    string Description { get; }
    string ResultText { get; }
    string Measurements { get; }
    /// <summary>Values tried so far.</summary>
    int Tried { get; }
    /// <summary>The gains found, with the way they steer (<see cref="GuidanceGainsOverride.Stanley"/>).</summary>
    GuidanceGainsOverride? Found { get; }
    void Start();
    void Stop(string why);
    void DropResult(string why);
    /// <summary>What the run measures, or the value it found, no longer fits the tractor (a steering setting
    /// changed, another vehicle profile loaded): it stops, and nothing found is offered or can be taken.</summary>
    void Invalidate(string why);
    void MarkAccepted(string text);
    void OnSample(in LineTuneSample s);
}

/// <summary>
/// Tuning on the line with both ways of steering (Renato, 5 Dec 2026: "is it possible to test both modes and
/// suggest the better one?"). The way the operator steers by is tuned first, as a run of its own would
/// (<see cref="First"/>, from the operator's values), then the other way (<see cref="Second"/>, from the operator's
/// values for it), at the speed the first one measured at, on the same line or the next pass; the best value of each
/// is then compared (<see cref="Choose"/>), and <em>Use these values</em> takes the better one with its way.
/// <para>Each run keeps all its rules: the values tried steer through the gains override only (the way with them:
/// <see cref="GuidanceGainsOverride.Stanley"/>, for the line only; a U-turn and contour steer the operator's way, with
/// his values), every cut, the waits for the line, the calm value after a swing. The other way's first value goes
/// in only once the operator's own way holds the line, so the way changes with the tractor on it. Fork only.</para>
/// </summary>
public sealed class LineTuneBothModes : ILineTuneSession
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly Func<bool, double, LineTuneRun> _otherRun;
    private readonly Action<string>? _log;
    private LineTuneStage _stage = LineTuneStage.Idle;
    private string _description = "", _result = "";
    private bool _between;   // the first run is done, the second starts once the line is back where it was

    /// <param name="first">The run on the operator's own way (<see cref="LineTuneRun.OwnMode"/>).</param>
    /// <param name="otherRun">Makes the run on the other way: its way and the speed to measure at.</param>
    public LineTuneBothModes(LineTuneRun first, Func<bool, double, LineTuneRun> otherRun, Action<string>? log = null)
    {
        First = first;
        _otherRun = otherRun;
        _log = log;
    }

    /// <summary>The run on the way the operator steers by.</summary>
    public LineTuneRun First { get; }
    /// <summary>The run on the other way (null until the first is done).</summary>
    public LineTuneRun? Second { get; private set; }
    /// <summary>Why the comparison chose as it did ("" until it did).</summary>
    public string Why { get; private set; } = "";
    /// <summary>The comparison ended (a value chosen, none found, or stopped).</summary>
    public Action? Ended { get; set; }

    public LineTuneStage Stage => _stage;
    public bool Active => _stage is LineTuneStage.Waiting or LineTuneStage.Measuring;
    public bool BothModes => true;
    // Ended with no value (neither way held the line, or stopped): nothing was chosen, so the operator's own way,
    // the first run's. The second run's way was given, and the calibration history said that way was the one chosen
    // (Sourcery on fork #541).
    public bool Stanley => Found?.Stanley ?? (Active ? (Second ?? First).Stanley : First.Stanley);
    public string Description => _description;
    public string ResultText => _result;
    public int Tried => First.Levels.Count + (Second?.Levels.Count ?? 0);
    public GuidanceGainsOverride? Found { get; private set; }

    public string Measurements
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var run in new[] { First, Second })
            {
                if (run == null || run.Measurements.Length == 0)
                    continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(ModeName(run.Stanley)).Append(":\n").Append(run.Measurements);
            }
            return sb.ToString();
        }
    }

    public void Start()
    {
        Found = null;
        Why = "";
        _result = "";
        _between = false;
        _stage = LineTuneStage.Waiting;
        _log?.Invoke(string.Create(Inv,
            $"Both ways: {ModeName(First.Stanley)} first (yours), then {ModeName(!First.Stanley)}, then the better one is proposed."));
        First.Start();
        Follow(First);
    }

    public void Stop(string why)
    {
        if (!Active)
            return;
        if (First.Active)
        {
            First.Stop(why);
            EndStopped(First.ResultText);
            return;
        }
        if (Second is { Active: true })
            Second.Stop(why);
        Finish(stoppedWhy: Second == null || Second.Stage == LineTuneStage.Stopped ? why : null);
    }

    public void DropResult(string why)
    {
        if (_stage != LineTuneStage.Result)
            return;
        Found = null;
        _stage = LineTuneStage.Stopped;
        _description = "";
        _result = why + " The value found was not used: run it again.";
        _log?.Invoke(_result);
    }

    /// <summary>
    /// What was measured no longer fits the tractor: the comparison stops and offers nothing, not the first way's
    /// value either (it was measured with the settings as they were). <see cref="Stop"/> offers that value, so
    /// stopped that way and dropped just after, the comparison was first kept in the calibration history as a value
    /// found (Sourcery on fork #541).
    /// </summary>
    public void Invalidate(string why)
    {
        if (!Active)
        {
            DropResult(why);
            return;
        }
        if (First.Active)
        {
            First.Stop(why);
            EndStopped(First.ResultText);
            return;
        }
        if (Second is { Active: true })
            Second.Stop(why);
        _between = false;
        Found = null;
        EndStopped(why + (First.Stage == LineTuneStage.Result
            ? " The value " + ModeName(First.Stanley) + " found was not used: run it again."
            : " Nothing was changed: your own values steer."));
    }

    public void MarkAccepted(string text)
    {
        _stage = LineTuneStage.Accepted;
        _result = text;
        _log?.Invoke(text);
    }

    public void OnSample(in LineTuneSample s)
    {
        if (!Active)
            return;
        if (Second == null)
        {
            if (!_between)
            {
                First.OnSample(s);
                if (First.Active)
                {
                    Follow(First);
                    return;
                }
                if (First.Stage == LineTuneStage.Stopped)
                {
                    EndStopped(First.ResultText);
                    return;
                }
                // A value found, or none: the other way all the same (it may hold the line where this one did not).
                _between = true;
                _log?.Invoke(First.Stage == LineTuneStage.Result
                    ? $"{ModeName(First.Stanley)} done, best {Values(First.Found!)}. Now {ModeName(!First.Stanley)}."
                    : $"{ModeName(First.Stanley)} done, no value held the line well. Now {ModeName(!First.Stanley)}.");
            }
            // The first run's last move back reaches the line a cycle or two later: the second run would take it
            // for the operator's hand and stop. Until it shows, the line is where it was before that move. Anywhere
            // else, or still there when the time for the move is up, the line was moved by hand (a nudge button, a
            // snap, the reset, another line): the comparison ends, as a run of one way does, with what the first way
            // found. The wait only looked at the time, so a line moved by hand in it was the second run's line once
            // the time was up (Sourcery on fork #541).
            double expect = First.ExpectedNudge;
            if (!double.IsNaN(expect) && Math.Abs(s.NudgeOffset - expect) > 0.005)
            {
                bool onItsWay = s.TimeS < First.MoveBackDueS && Math.Abs(s.NudgeOffset - First.NudgeBeforeLastMove) <= 0.005;
                if (!onItsWay)
                {
                    _between = false;
                    Finish(stoppedWhy: "The line was moved by hand.");
                    return;
                }
                _stage = LineTuneStage.Waiting;
                _description = string.Create(Inv, $"{ModeName(First.Stanley)} done. Moving the line back, then {ModeName(!First.Stanley)}.");
                return;
            }
            _between = false;
            Second = _otherRun(!First.Stanley, First.RunSpeedKmh);
            Second.Start();
        }
        Second.OnSample(s);
        if (Second.Active)
        {
            Follow(Second);
            return;
        }
        Finish(stoppedWhy: Second.Stage == LineTuneStage.Stopped ? FirstSentence(Second.ResultText) : null);
    }

    private void Follow(LineTuneRun run)
    {
        _stage = run.Stage;
        _description = (run == First
                ? $"{ModeName(run.Stanley)} first (1 of 2), then {ModeName(!run.Stanley)}. "
                : $"Now {ModeName(run.Stanley)} (2 of 2). ")
            + run.Description;
    }

    private void EndStopped(string text)
    {
        _stage = LineTuneStage.Stopped;
        _description = "";
        _result = text;
        _log?.Invoke("Both ways stopped: " + text);
        Ended?.Invoke();
    }

    /// <summary>Both runs are over (or the second never ran): compare, or offer what was found.</summary>
    /// <param name="stoppedWhy">The second run was stopped (or never started) for this reason.</param>
    private void Finish(string? stoppedWhy)
    {
        _description = "";
        var own = First.Stage == LineTuneStage.Result ? First.FoundLevel : null;
        var other = Second?.Stage == LineTuneStage.Result ? Second.FoundLevel : null;
        string ownName = ModeName(First.Stanley), otherName = ModeName(!First.Stanley);
        double kmh = First.RunSpeedKmh > 0 ? First.RunSpeedKmh : Second?.RunSpeedKmh ?? 0;

        if (stoppedWhy != null)
        {
            // The other way was not measured to the end: what the first one found is still an answer, said as such.
            if (own == null)
            {
                EndStopped(stoppedWhy + " " + otherName + " was not measured to the end, and " + ownName
                    + " found no value that held the line well. Nothing was changed: your own values steer.");
                return;
            }
            Found = First.Found;
            Why = otherName + " not measured";
            Done(stoppedWhy + " " + otherName + " was not measured to the end, so this is " + ownName + "'s value only: "
                + Line(First.Found!, own) + ".", own, kmh);
            return;
        }

        var choice = Choose(own, other, ownName, otherName);
        if (choice == null)
        {
            _stage = LineTuneStage.Failed;
            _result = "Neither " + ownName + " nor " + otherName
                + " brought the tractor back to the line well; what each value did is below. Your own values steer. "
                + "If the wheels themselves swing or answer late, tune them in the Steer Wizard (Tune steering).";
            _log?.Invoke("Both ways ended (Failed): " + _result);
            Ended?.Invoke();
            return;
        }
        var (pickOther, why) = choice.Value;
        var winRun = pickOther ? Second! : First;
        var win = pickOther ? other! : own!;
        var lose = pickOther ? own : other;
        var loseRun = pickOther ? First : Second!;
        Found = winRun.Found;
        Why = why;
        var sb = new StringBuilder();
        if (why == Tie)
            sb.Append(ownName).Append(" and ").Append(otherName).Append(" came back about the same, so you stay on ")
                .Append(ownName).Append(". ");
        else
            sb.Append(ModeName(winRun.Stanley)).Append(" is better here: ").Append(why).Append(". ");
        sb.Append(Line(winRun.Found!, win)).Append('.');
        sb.Append(lose != null
            ? " " + ModeName(loseRun.Stanley) + "'s best, " + Values(loseRun.Found!) + ": " + Numbers(lose) + "."
            : " " + ModeName(loseRun.Stanley) + ": no value held the line well.");
        sb.Append(" Now in use: ").Append(ownName).Append(", ").Append(Values(First.Operator)).Append('.');
        if (pickOther)
            sb.Append(" Use these values switches AutoSteer to ").Append(ModeName(winRun.Stanley)).Append('.');
        else if (why != Tie)
            sb.Append(" You stay on ").Append(ModeName(winRun.Stanley)).Append('.');
        Done(sb.ToString(), win, kmh);
    }

    private void Done(string text, LineTuneLevel level, double kmh)
    {
        var sb = new StringBuilder(text);
        sb.Append(string.Create(Inv, $" Both measured at {kmh:0.0} km/h."));
        if (!level.Good(LineTuneRun.StepM))
            sb.Append(string.Create(Inv,
                    $" No value came back without going more than {LineTuneRun.GoodOvershootShare * LineTuneRun.StepM * 100:0} cm past the line; this one went past it the least. ")
                + LineTuneRun.NotCleanAdvice);
        sb.Append(" If you work faster than that, measure again at that speed: a value found slower can swing there.");
        _stage = LineTuneStage.Result;
        _result = sb.ToString();
        _log?.Invoke("Both ways ended (Result): " + _result);
        Ended?.Invoke();
    }

    /// <summary>
    /// The better of the two ways' best values, or null when neither found one. A value that came back well (little
    /// past the line, at most one swing: <see cref="LineTuneLevel.Good"/>) beats one that only came back
    /// (<see cref="LineTuneLevel.CameBack"/>), which beats none. Between two good ones, the clearly quicker (by the share
    /// and slack the runs choose values with), then the one less past the line (by more than
    /// <see cref="LineTuneRun.LeastPastSlackM"/>), then fewer swings; between two that only came back, less past the line
    /// first. Otherwise the operator's own way stays: the way is not changed for nothing.
    /// </summary>
    /// <returns>Whether the other way wins, and why, in words for the operator.</returns>
    public static (bool PickOther, string Why)? Choose(LineTuneLevel? own, LineTuneLevel? other, string ownName, string otherName)
    {
        int ownRank = Rank(own), otherRank = Rank(other);
        if (ownRank == 0 && otherRank == 0)
            return null;
        if (ownRank != otherRank)
        {
            bool o = otherRank > ownRank;
            var loser = o ? own : other;
            string loserName = o ? ownName : otherName;
            string why = loser == null || Rank(loser) == 0
                ? (o ? otherName : ownName) + " held the line and " + loserName + " did not"
                : string.Create(Inv, $"it came back to the line no more than {LineTuneRun.GoodOvershootShare * LineTuneRun.StepM * 100:0} cm past it, {loserName} went {loser.OvershootM * 100:0} cm past");
            return (o, why);
        }
        var a = own!;
        var b = other!;
        bool good = ownRank == 2;
        if (good)
        {
            if (Quicker(b, a)) return (true, Faster(b, a));
            if (Quicker(a, b)) return (false, Faster(a, b));
        }
        if (b.OvershootM + LineTuneRun.LeastPastSlackM < a.OvershootM) return (true, LessPast(b, a, good));
        if (a.OvershootM + LineTuneRun.LeastPastSlackM < b.OvershootM) return (false, LessPast(a, b, good));
        if (!good)
        {
            if (Quicker(b, a)) return (true, Faster(b, a));
            if (Quicker(a, b)) return (false, Faster(a, b));
        }
        if (b.Swings < a.Swings) return (true, "about as quick and as far past the line, with fewer swings");
        if (a.Swings < b.Swings) return (false, "about as quick and as far past the line, with fewer swings");
        return (false, Tie);
    }

    /// <summary>Why the operator's own way stays when the two came back about the same.</summary>
    public const string Tie = "about the same";

    private static int Rank(LineTuneLevel? l) => l == null ? 0 : l.Good(LineTuneRun.StepM) ? 2 : l.CameBack ? 1 : 0;

    /// <summary><paramref name="a"/> settles clearly quicker than <paramref name="b"/>: as the runs choose between values.</summary>
    private static bool Quicker(LineTuneLevel a, LineTuneLevel b) =>
        a.SettleS * LineTuneRun.ChoiceShare + LineTuneRun.ChoiceSlackS < b.SettleS;

    private static string Faster(LineTuneLevel w, LineTuneLevel l) =>
        string.Create(Inv, $"back on the line quicker, {w.SettleS:0.0} s against {l.SettleS:0.0} s");

    private static string LessPast(LineTuneLevel w, LineTuneLevel l, bool aboutAsQuick) =>
        string.Create(Inv, $"{(aboutAsQuick ? "about as quick, and " : "")}less past the line, {w.OvershootM * 100:0} cm against {l.OvershootM * 100:0} cm");

    internal static string ModeName(bool stanley) => stanley ? "Stanley" : "Pure Pursuit";

    /// <summary>The values of a way: what <em>Use these values</em> sets.</summary>
    internal static string Values(GuidanceGainsOverride g) => g.Stanley == true
        ? string.Create(Inv, $"Aggressiveness {g.StanleyDistanceGain:0.0#}, Overshoot Reduction {g.StanleyHeadingGain:0.0#}")
        : string.Create(Inv, $"Steer Response {g.LookAheadHold:0.0#}");

    private static string Numbers(LineTuneLevel l) =>
        string.Create(Inv, $"back in {l.SettleS:0.0} s, {l.OvershootM * 100:0} cm past it")
        + (l.Swings == 0 ? "" : l.Swings == 1 ? ", 1 swing" : string.Create(Inv, $", {l.Swings} swings"));

    private static string Line(GuidanceGainsOverride g, LineTuneLevel l) =>
        ModeName(g.Stanley == true) + ", " + Values(g) + ": " + string.Create(Inv, $"back on a line moved {LineTuneRun.StepM * 100:0} cm in {l.SettleS:0.0} s, {l.OvershootM * 100:0} cm past it")
        + (l.Swings == 0 ? "" : l.Swings == 1 ? ", 1 swing" : string.Create(Inv, $", {l.Swings} swings"));

    private static string FirstSentence(string text)
    {
        int end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }
}
