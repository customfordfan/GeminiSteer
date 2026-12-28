// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.FieldJobScenarios.Tests;

/// <summary>
/// Steering the tractor for the implement on a whole job: a trailed no-till drill that slides downhill on a 5° side
/// slope, with a GPS board of its own. J21 works with the steering for the implement off, J22 is the same job with it on,
/// and must not leave the drill further from its pass than J21 did. In J23 a careless operator switches it on with a measure
/// missing, and the drill's board loses its power in the middle of a pass.
/// </summary>
public static class ImplementSteerJobs
{
    /// <summary>The drill's antenna: over its discs, 2.5 m behind the pin and 2.2 m up.</summary>
    private static readonly (double BehindPin, double Height) Board = (2.5, 2.2);
    private const double SlopeDeg = 5, SlipDegPerRollDeg = 0.3;
    /// <summary>The U-turns after which the operator has seen enough: seven passes and the way back to each.</summary>
    private const int Turns = 6;

    public static IEnumerable<JobSpec> Jobs()
    {
        var off = new DrillWatch(steer: false, against: null);
        yield return Job("J21", "Baetas on a side slope, the drill sliding downhill, the tractor on the line",
            "J14's Case Maxxum and semi-mounted no-till drill on a field that falls 5° to the east, the drill sliding downhill as it did on the tester's slopes (about 11 cm at 5°). The drill has a GPS board of its own; steering for the implement is off, so the tractor keeps to the line and the drill runs beside its pass. Six U-turns.",
            off.BeforeStartAsync, off.OnFixAsync, off.Judge);
        var on = new DrillWatch(steer: true, against: off);
        yield return Job("J22", "Baetas on a side slope, the tractor steered for the drill",
            "J21's job once more with 'Steer the tractor for the implement' on: the tractor should run uphill of the line by itself so that the drill stays on its pass, never further from it than with the tractor on the line, and AutoSteer should stay on.",
            on.BeforeStartAsync, on.OnFixAsync, on.Judge);
        var careless = new CarelessWatch();
        yield return Job("J23", "Baetas on a side slope, the drill's GPS measures forgotten and its power lost",
            "J22's machine in careless hands: the operator ticks 'Steer the tractor for the implement' without typing how far the antenna is behind the hitch (it must be refused, with what is missing), types it and ticks it again. In the middle of the third pass the drill's GPS board loses its power for 20 s: AgOpenWeb must give the tractor back with its alarm and say why, never steer on by the line as if nothing had happened; with the power back the operator engages again.",
            careless.BeforeStartAsync, careless.OnFixAsync, careless.Judge);
    }

    private static JobSpec Job(string code, string title, string story, Func<JobRun, Task> beforeStart,
        Func<JobRun, Task> onFix, Action<Scenario, JobRun, Action<Severity, string, string>> judge) =>
        new(code, title, story, "Baetas", "1 Principal AB 8 deg", Machines.Maxxum, Machines.DirettaCorsa300, RigJobs.Puma)
        {
            HeadlandM = 18, UTurnRadius = 4.3, UTurnDistanceFromBoundary = 2.8, UTurnStyle = 2,
            Extra = new[] { "uturn.extension:12.5" }, SpeedKmh = 8, PassCheck = true, SimulatedClock = true,
            SlopeDeg = SlopeDeg, SlipDegPerRollDeg = SlipDegPerRollDeg, ImplementBoard = Board, WheelAngleSensor = true,
            BeforeStart = beforeStart, OnFix = onFix, ExtraJudge = judge,
        };

    private static async Task TypeBoardAsync(JobRun r, bool behindHitch)
    {
        await r.SendAsync("config.set", JobRun.F($"conn.implementGpsAntennaHeight:{Board.Height}"));
        if (behindHitch) await r.SendAsync("config.set", JobRun.F($"conn.implementGpsAntennaBehindHitch:{Board.BehindPin}"));
        await r.SendAsync("config.set", "conn.implementGpsEnabled:1");
    }

    /// <summary>The operator ticks the box; true when the app took it.</summary>
    private static async Task<bool> SwitchOnAsync(JobRun r)
    {
        // the tractor rolling, so the app has a fix of now with its roll
        await r.RollAsync(10);
        await r.SendAsync("implementSteer.set", "1");
        return await r.Rig.ReadAsync(() => r.Rig.Store.Connections.ImplementSteerEnabled);
    }

    /// <summary>The operator stops after <see cref="Turns"/> U-turns.</summary>
    private static void StopWhenSeenEnough(JobRun r)
    {
        if (r.TurnsStarted <= Turns || r.Stopped) return;
        r.EndedBy = JobRun.F($"the operator stopped after {Turns} U-turns (this job is a few passes on a slope)");
        r.EndedEarly = true; r.Stopped = true; r.Did(r.EndedBy);
    }

    /// <summary>How far the real drill is from its pass where it works: from 60 m after each U-turn to the next.</summary>
    private sealed class DrillWatch
    {
        private const double SettledM = 60;
        /// <summary>What a pass on or off may differ by before it says anything about the steering, m.</summary>
        private const double SameM = 0.005;
        private readonly bool _steer;
        private readonly DrillWatch? _against;
        private readonly List<double> _off = new();
        private int _notSteering;

        public DrillWatch(bool steer, DrillWatch? against) { _steer = steer; _against = against; }

        public double Mean => _off.Count == 0 ? double.NaN : _off.Average();
        public double P95 => _off.Count == 0 ? double.NaN : _off.Order().ElementAt((int)(_off.Count * 0.95));

        public async Task BeforeStartAsync(JobRun r)
        {
            _off.Clear(); _notSteering = 0;
            await TypeBoardAsync(r, behindHitch: true);
            if (_steer && !await SwitchOnAsync(r)) r.Harness("steering for the implement was not switched on");
        }

        public Task OnFixAsync(JobRun r)
        {
            if (r.LegM >= SettledM && r.Pass != int.MinValue)
            {
                var c = r.Truth.ToolCentre;
                _off.Add(Math.Abs(r.U((c.E, c.N)) - (r.Pass + 0.5) * r.Spacing));
                if (_steer && !r.Rig.ImplementSteering) _notSteering++;
            }
            StopWhenSeenEnough(r);
            return Task.CompletedTask;
        }

        public void Judge(Scenario sc, JobRun r, Action<Severity, string, string> flag)
        {
            if (r.ShortStopped) return;
            if (_off.Count < 1000) { r.Harness(JobRun.F($"only {_off.Count} fixes of settled passes: the job says nothing about the drill")); return; }
            sc.Step(JobRun.F($"steering for the implement {(_steer ? "on" : "off")}: on its passes, {SettledM:0} m after each U-turn and on, the drill ran {Mean * 100:0.0} cm from its pass on average, 95 % of the way within {P95 * 100:0.0} cm ({_off.Count} fixes)"));
            if (!_steer) return;
            if (r.Reengaged > 0)
                flag(Severity.Bug, "IMPLEMENT-STEER-STOPPED", $"AutoSteer went off {r.Reengaged} time(s) with nothing wrong with either GPS.");
            if (_notSteering > 0)
                flag(Severity.Bug, "IMPLEMENT-STEER-NOT-STEERING", JobRun.F($"{_notSteering * JobRun.FixSeconds:0} s of the passes were not steered for the implement with its switch on."));
            if (_against is not { } off || double.IsNaN(off.Mean)) { sc.Note("J21 was not run with this job: not compared with the tractor on the line"); return; }
            if (Mean > off.Mean + SameM || P95 > off.P95 + SameM)
                flag(Severity.Bug, "IMPLEMENT-STEER-WORSE", JobRun.F($"the drill ran {Mean * 100:0.0} cm from its pass on average (95 % within {P95 * 100:0.0} cm) steered for it, and {off.Mean * 100:0.0} cm (95 % within {off.P95 * 100:0.0} cm) with the tractor on the line."));
        }
    }

    private sealed class CarelessWatch
    {
        private const double OutageS = 20, GiveBackS = 3;
        private const string Missing = "Measure how far the implement's antenna is behind its hitch";
        private bool _refused, _taken, _saidWhyRefused, _saidWhyStopped;
        private double _cutAt = -1, _offAfter = -1;
        // steering with the GPS dead after it was engaged again: this time, and the longest time
        private double _steeredOnS, _longestS;
        private bool _backOn;

        public async Task BeforeStartAsync(JobRun r)
        {
            await TypeBoardAsync(r, behindHitch: false);
            _refused = !await SwitchOnAsync(r);
            _saidWhyRefused = r.Collect().Any(s => s.Contains(Missing, StringComparison.Ordinal));
            await TypeBoardAsync(r, behindHitch: true);
            _taken = await SwitchOnAsync(r);
        }

        public Task OnFixAsync(JobRun r)
        {
            bool engaged = r.Rig.LastCycle?.IsAutoSteerEngaged == true;
            if (_cutAt < 0 && r.TurnsStarted == 2 && r.LegM > 60)
            {
                _cutAt = r.Seconds; r.ImplementBoardOn = false;
                r.Did("the cable to the drill's GPS board comes loose");
            }
            else if (_cutAt >= 0 && !_backOn)
            {
                if (!engaged && _offAfter < 0) _offAfter = r.Seconds - _cutAt;
                _steeredOnS = engaged && _offAfter >= 0 ? _steeredOnS + JobRun.FixSeconds : 0;
                _longestS = Math.Max(_longestS, _steeredOnS);
                if (r.Seconds - _cutAt >= OutageS)
                {
                    _backOn = true; r.ImplementBoardOn = true;
                    r.Did("the operator plugs the drill's GPS board in again");
                }
            }
            StopWhenSeenEnough(r);
            return Task.CompletedTask;
        }

        public void Judge(Scenario sc, JobRun r, Action<Severity, string, string> flag)
        {
            _saidWhyStopped = r.Said.Any(s => s.Contains("implement", StringComparison.OrdinalIgnoreCase) && s.Contains("AutoSteer off", StringComparison.OrdinalIgnoreCase));
            if (!_refused) flag(Severity.Bug, "IMPLEMENT-STEER-UNMEASURED", "steering for the implement was switched on with no distance from the hitch to its antenna.");
            else if (!_saidWhyRefused) flag(Severity.Bug, "IMPLEMENT-STEER-NO-REASON", "steering for the implement was refused and the screen did not say which measure is missing.");
            if (!_taken) flag(Severity.Bug, "IMPLEMENT-STEER-REFUSED", "steering for the implement was refused with every measure typed.");
            if (_cutAt < 0) { r.Harness("the job ended before the drill's board lost its power"); return; }
            if (_offAfter < 0 || _offAfter > GiveBackS)
                flag(Severity.Bug, "IMPLEMENT-GPS-LOST-STEERED-ON", _offAfter < 0
                    ? JobRun.F($"AutoSteer stayed on for the {OutageS:0} s the drill's GPS was dead.")
                    : JobRun.F($"AutoSteer steered on for {_offAfter:0.0} s after the drill's GPS went dead."));
            else sc.Step(JobRun.F($"the drill's GPS dead: AutoSteer off after {_offAfter:0.0} s"));
            if (!_saidWhyStopped) flag(Severity.Bug, "IMPLEMENT-GPS-LOST-NOT-SAID", "AutoSteer went off with the drill's GPS dead and the screen did not say it was the implement's GPS.");
            if (_longestS > GiveBackS + JobRun.FixSeconds)
                flag(Severity.Bug, "IMPLEMENT-GPS-LOST-STEERED-ON", JobRun.F($"engaged again with the drill's GPS still dead, AutoSteer steered for {_longestS:0.0} s."));
        }
    }
}
