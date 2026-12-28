// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels.LineTune;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.ViewModels.Tests.LineTune;

/// <summary>
/// The <em>Tune on the line</em> panel's view model: it feeds the cycles to the run, moves the line
/// through the nudge intent, steers the values tried only through the pipeline's override, and
/// changes the settings only on Use these values.
/// </summary>
[TestFixture]
public class LineTuneViewModelTests
{
    private ConfigurationStore _store = null!;
    private IConfigurationService _config = null!;
    private IGpsPipelineService _pipeline = null!;
    private IPipelineIntents _intents = null!;
    private LineTuneViewModel _vm = null!;
    private LineTuneSim _sim = null!;
    private readonly object _track = new();

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        _store.Guidance.IsPurePursuit = true;
        _store.Guidance.GoalPointLookAheadHold = 4.0;
        _store.Guidance.GoalPointLookAheadMult = 1.4;
        _store.Guidance.GoalPointAcquireFactor = 0.9;
        _store.Guidance.MinLookAheadDistance = 2.0;
        _config = Substitute.For<IConfigurationService>();
        _config.Store.Returns(_store);
        _pipeline = Substitute.For<IGpsPipelineService>();
        _intents = Substitute.For<IPipelineIntents>();
        _sim = new LineTuneSim { Hold = 4.0, Mult = 1.4, Acquire = 0.9, MinLookAhead = 2.0 };
        // The VM's actions reach the simulated tractor, as they reach the pipeline.
        _intents.When(i => i.RequestGuidanceNudge(Arg.Any<double>())).Do(c => _sim.Nudge(c.Arg<double>()));
        _pipeline.When(p => p.SetGuidanceGainsOverride(Arg.Any<GuidanceGainsOverride?>()))
            .Do(c => _sim.SetGains(c.Arg<GuidanceGainsOverride?>()));
        _vm = new LineTuneViewModel(_pipeline, _intents, _config) { NowS = () => _sim.Time };
        for (int i = 0; i < 100; i++) _sim.Cycle();
    }

    private GpsCycleResult Cycle()
    {
        var s = _sim.Cycle();
        return new GpsCycleResult
        {
            GpsValid = true,
            FixQuality = 4,
            Speed = s.SpeedKmh / 3.6,
            IsAutoSteerEngaged = s.Engaged,
            Guidance = new GuidanceSnapshot
            {
                IsGuidanceActive = true,
                CrossTrackError = s.Xte,
                NudgeOffset = s.NudgeOffset,
                IsHeadingSameWay = s.HeadingSameWay,
                HowManyPathsAway = s.Pass,
            },
            YouTurn = new YouTurnSnapshot { IsEnabled = false },
        };
    }

    private void Run(double seconds)
    {
        for (double t = 0; t < seconds && (_vm.Active || t == 0); t += LineTuneSim.CycleS)
            _vm.OnCycle(Cycle(), _track);
    }

    [Test]
    public void A_run_finds_a_value_that_goes_into_the_settings_only_on_use()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _vm.StartCommand.Execute(null);
        Assert.That(_vm.Active, Is.True);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0), "not before Use these values");
        Assert.That(_sim.Override, Is.Null);
        Assert.That(_vm.Measurements, Does.Contain("Steer Response 4.0"));

        // The value found is the one named in the result, and the one that goes into the settings.
        var found = System.Text.RegularExpressions.Regex.Match(_vm.ResultText, @"Steer Response (\d+(?:\.\d+)?)");
        Assert.That(found.Success, Is.True, _vm.ResultText);
        double proposed = double.Parse(found.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(proposed, Is.Not.EqualTo(4.0), "the scenario: the run found another value");

        _vm.AcceptCommand.Execute(null);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Accepted));
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(proposed).Within(0.006));
        _config.Received(1).SaveProfiles("Maxxum", Arg.Any<string>());
        Assert.That(_vm.ResultText, Does.Contain("saved with the vehicle Maxxum"));
    }

    [Test]
    public void What_the_run_did_goes_to_the_log()
    {
        // Nothing of a run was in a bug report: what it did had to be read from the positions.
        var log = new List<string>();
        _vm.Log = log.Add;
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result));
        Assert.That(log[0], Does.StartWith("Started: Pure Pursuit, Steer Response 4.0"));
        Assert.That(log.Any(l => l.StartsWith("Ended (Result):")), Is.True);
        _vm.AcceptCommand.Execute(null);
        Assert.That(log[^1], Does.StartWith("In use now"));
    }

    [Test]
    public void Keep_the_old_values_changes_nothing()
    {
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        _vm.DiscardCommand.Execute(null);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Accepted), "the result is closed");
        Assert.That(_vm.ResultText, Does.Contain("old values stay"));
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0));
        _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>());
        // And it can't be taken afterwards.
        _vm.AcceptCommand.Execute(null);
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0));
    }

    [Test]
    public void The_integral_changed_during_the_run_stops_it()
    {
        _vm.StartCommand.Execute(null);
        Run(5);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
        _store.Guidance.PurePursuitIntegralGain += 0.1;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));
        Assert.That(_sim.Override, Is.Null);
    }

    [Test]
    public void Another_vehicle_loaded_stops_the_run_whatever_its_values()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _vm.StartCommand.Execute(null);
        Run(5);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
        _store.ActiveVehicleProfileName = "Puma"; // the same guidance values: no setting changes
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));
        Assert.That(_sim.Override, Is.Null);
        Assert.That(_vm.ResultText, Does.Contain("vehicle profile"));
    }

    [Test]
    public void A_value_found_is_not_taken_after_another_vehicle_was_loaded_or_a_setting_changed([Values] bool vehicle)
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        if (vehicle) _store.ActiveVehicleProfileName = "Puma";
        else _store.Guidance.GoalPointLookAheadMult = 1.6;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));

        _vm.AcceptCommand.Execute(null);
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0), "the value found is not written");
        _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>());
    }

    [Test]
    public void A_save_that_fails_still_says_the_values_are_in_use()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _config.When(c => c.SaveProfiles(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new System.IO.IOException("disk full"));
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);

        Assert.DoesNotThrow(() => _vm.AcceptCommand.Execute(null));
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Accepted));
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.Not.EqualTo(4.0));
        Assert.That(_vm.ResultText, Does.Contain("In use now").And.Contain("not saved"));
    }

    [Test]
    public void A_steering_setting_changed_during_the_run_stops_it()
    {
        _vm.StartCommand.Execute(null);
        Run(5);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
        _store.Guidance.GoalPointLookAheadHold = 3.3;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));
        Assert.That(_sim.Override, Is.Null);
        Assert.That(_vm.ResultText, Does.Contain("setting was changed"));
    }

    [Test]
    public void A_module_or_vehicle_steering_setting_changed_during_the_run_stops_it([Values] bool module)
    {
        // The sliders beside the panel: the module's gain, the largest steer angle. The wheels
        // answer another way after the change, so the values tried before and after don't compare.
        _vm.StartCommand.Execute(null);
        Run(5);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
        if (module) _store.AutoSteer.ProportionalGain += 10;
        else _store.Vehicle.MaxSteerAngle -= 5;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));
        Assert.That(_sim.Override, Is.Null);
        Assert.That(_vm.ResultText, Does.Contain("setting was changed"));
    }

    [Test]
    public void A_value_found_is_not_taken_after_a_module_or_vehicle_steering_setting_changed([Values] bool module)
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        if (module) _store.AutoSteer.MinPwm += 5;
        else _store.Vehicle.Wheelbase += 0.3;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));

        _vm.AcceptCommand.Execute(null);
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0), "the value found is not written");
    }

    // The dead zone holds the wheels near the line; the implement's offset, width and overlap and another
    // tool profile move the line the run steers: a value measured before and after them does not compare,
    // and one found is not the operator's to take (Sourcery on the review copy of official #805).
    [TestCase("deadzoneHeading")]
    [TestCase("deadzoneDelay")]
    [TestCase("toolOffset")]
    [TestCase("toolWidth")]
    [TestCase("toolOverlap")]
    [TestCase("toolProfile")]
    // The pass spacing is the sections' widths less the overlap, and how the implement hangs moves the line
    // round a bend or by a trailed implement's slip (Sourcery on fork #642).
    [TestCase("sectionWidth")]
    [TestCase("sectionCount")]
    [TestCase("toolMount")]
    [TestCase("frontReach")]
    [TestCase("trailedLength")]
    [TestCase("drawbar")]
    [TestCase("frontHitch")]
    public void A_dead_zone_or_a_tool_change_stops_the_run_and_drops_a_value_found(string what)
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _store.ActiveToolProfileName = "Drill";
        _vm.StartCommand.Execute(null);
        Run(5);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
        Change(what);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped), what);
        Assert.That(_sim.Override, Is.Null);

        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        Change(what);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped), what);
        _vm.AcceptCommand.Execute(null);
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0), "the value found is not written");

        void Change(string w)
        {
            switch (w)
            {
                case "deadzoneHeading": _store.AutoSteer.DeadzoneHeading += 0.1; break;
                case "deadzoneDelay": _store.AutoSteer.DeadzoneDelay += 1; break;
                case "toolOffset": _store.Tool.Offset += 0.2; break;
                case "toolWidth": _store.Tool.Width += 0.5; break;
                case "toolOverlap": _store.Tool.Overlap += 0.1; break;
                case "sectionWidth": _store.Tool.SetSectionWidth(0, _store.Tool.GetSectionWidth(0) + 20); break;
                case "sectionCount": _store.NumSections += 1; break;
                case "toolMount": _store.Tool.IsToolFrontFixed = !_store.Tool.IsToolFrontFixed; break;
                case "frontReach": _store.Tool.WorkingPointFromHitch += 0.5; break;
                case "trailedLength": _store.Tool.TrailingHitchLength += 0.5; break;
                case "drawbar": _store.Vehicle.HitchLength += 0.2; break;
                case "frontHitch": _store.Vehicle.FrontHitchLength += 0.2; break;
                default: _store.ActiveToolProfileName += " 2"; break;
            }
        }
    }

    [Test]
    public void A_setting_that_is_not_steering_leaves_the_run_alone()
    {
        _vm.StartCommand.Execute(null);
        Run(5);
        _store.AutoSteer.LightbarEnabled = !_store.AutoSteer.LightbarEnabled;
        _store.Vehicle.AntennaHeight += 0.1;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
    }

    // The page and a profile set the sections' widths again whole, often to what they were: the pass spacing
    // unchanged, the line has not moved.
    [Test]
    public void The_sections_widths_set_again_as_they_were_leave_the_run_alone()
    {
        _vm.StartCommand.Execute(null);
        Run(5);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
        _store.Tool.SetSectionWidth(0, _store.Tool.GetSectionWidth(0));
        _store.Tool.SetAllSectionWidths(_store.Tool.GetSectionWidth(0));
        _store.Tool.SetSectionWidth(5, _store.Tool.GetSectionWidth(5) + 30); // a section the tool does not have
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));
    }

    // The page stops the run whenever its panel closes, whatever its last Status frame said (Sourcery on fork
    // #642): with a value found waiting for an answer that stop changes nothing.
    [Test]
    public void A_stop_with_a_value_found_waiting_keeps_it()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        string result = _vm.ResultText;
        _vm.StopCommand.Execute(null);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result));
        Assert.That(_vm.ResultText, Is.EqualTo(result));
        _vm.AcceptCommand.Execute(null);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Accepted));
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.Not.EqualTo(4.0), "the value found is written");
    }

    [Test]
    public void The_browser_in_control_going_away_stops_the_run()
    {
        _vm.StartCommand.Execute(null);
        Run(5);
        _vm.OnControlEnded();
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));
        Assert.That(_sim.Override, Is.Null);
        _sim.Cycle();
        Assert.That(_sim.NudgeOffset, Is.EqualTo(0).Within(1e-9));
    }

    [Test]
    public void Stanley_tunes_the_Stanley_gains()
    {
        _store.Guidance.IsPurePursuit = false;
        _store.Guidance.StanleyDistanceErrorGain = 0.8;
        _store.Guidance.StanleyHeadingErrorGain = 1.0;
        _sim.Stanley = true;
        _vm.StartCommand.Execute(null);
        Assert.That(_vm.Stanley, Is.True);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        _vm.AcceptCommand.Execute(null);
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0), "Steer Response untouched");
        Assert.That(_store.Guidance.StanleyDistanceErrorGain, Is.Not.EqualTo(0.8));
    }

    [Test]
    public void Contour_guidance_or_no_RTK_fix_waits()
    {
        _vm.StartCommand.Execute(null);
        for (int i = 0; i < 50; i++)
        {
            var r = Cycle() with { FixQuality = 5 };
            _vm.OnCycle(r, _track);
        }
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Waiting));
        Assert.That(_vm.Description, Does.Contain("RTK"));
        _intents.DidNotReceive().RequestGuidanceNudge(Arg.Any<double>());
    }

    // ------------------------------------------------------------ the calibration history (fork only)

    [Test]
    public void Every_value_tried_is_kept_in_the_calibration_history_and_what_was_done_with_it()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _vm.StartCommand.Execute(null);
        Run(900);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);

        var found = _store.Calibrations.Latest(CalibrationKinds.LineTune)!;
        Assert.Multiple(() =>
        {
            Assert.That(found.Outcome, Is.EqualTo(CalibrationOutcomes.Found));
            Assert.That(found.Vehicle, Is.EqualTo("Maxxum"));
            Assert.That(found.Get("lookAheadHoldBefore"), Is.EqualTo(4.0));
            Assert.That(found.Get("lookAheadHold"), Is.Not.EqualTo(4.0));
            Assert.That(found.Get("speedKmh"), Is.GreaterThan(0));
            Assert.That(found.Tables["levels"].Rows, Has.Count.EqualTo(_vm.LevelsTried));
            Assert.That(found.Tables["levels"].Rows.Select(r => r[0]), Does.Contain(4.0));
            Assert.That(found.Notes, Has.Some.StartsWith("Steer Response 4.0:"));
        });

        _vm.AcceptCommand.Execute(null);

        var taken = _store.Calibrations.Latest(CalibrationKinds.LineTune)!;
        Assert.That(taken.Outcome, Is.EqualTo(CalibrationOutcomes.Taken));
        Assert.That(taken.Get("lookAheadHold"), Is.EqualTo(_store.Guidance.GoalPointLookAheadHold).Within(0.006));
    }

    [Test]
    public void A_run_stopped_by_another_vehicle_is_kept_for_the_vehicle_it_was_measured_on()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        var heard = new List<CalibrationRecord>();
        _store.Calibrations.Recorded += heard.Add;
        _vm.StartCommand.Execute(null);
        Run(60);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));

        _store.ActiveVehicleProfileName = "Puma";

        Assert.That(heard, Has.Count.EqualTo(1), "what the run had moved is kept");
        Assert.That(heard[0].Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
        Assert.That(heard[0].Vehicle, Is.EqualTo("Maxxum"), "written to the history of the vehicle it was measured on");
        Assert.That(_store.Calibrations.Records, Is.Empty, "not shown as the Puma's");
    }

    [Test]
    public void A_run_keeps_the_look_ahead_settings_it_was_measured_with()
    {
        // Sourcery on fork #422: a run ended by another vehicle profile (its settings loaded one by one) read the new
        // profile's look-ahead settings into the old one's history.
        double mult = _store.Guidance.GoalPointLookAheadMult;
        _vm.StartCommand.Execute(null);
        Run(60);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Measuring));

        _store.Guidance.GoalPointLookAheadMult = mult + 0.5; // the next profile's, as it is loaded

        var r = _store.Calibrations.Latest(CalibrationKinds.LineTune)!;
        Assert.That(r.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
        Assert.That(r.Get("lookAheadMult"), Is.EqualTo(mult).Within(0.0001));
    }

    // ------------------------------------------------------------ both ways (fork only, 5 Dec 2026)

    [Test]
    public void Both_modes_take_the_better_way_with_its_values_only_on_use_and_keep_every_value()
    {
        // The operator steers by Stanley with a calm Aggressiveness; on this tractor Pure Pursuit gets back quicker.
        _store.ActiveVehicleProfileName = "Maxxum";
        _store.Guidance.IsPurePursuit = false;
        _store.Guidance.StanleyDistanceErrorGain = 0.8;
        _store.Guidance.StanleyHeadingErrorGain = 1.0;
        _sim.Stanley = true;
        _sim.StanleyDist = 0.8;
        _sim.StanleyHead = 1.0;
        var heard = new List<CalibrationRecord>();
        _store.Calibrations.Recorded += heard.Add;

        _vm.StartBothCommand.Execute(null);
        Assert.That(_vm.BothModes, Is.True);
        Assert.That(_vm.Stanley, Is.True, "his own way first");
        Run(1800);
        TestContext.Out.WriteLine(_vm.ResultText);
        TestContext.Out.WriteLine(_vm.Measurements);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Result), _vm.ResultText);
        Assert.That(_vm.ResultText, Does.StartWith("Pure Pursuit is better here"));
        Assert.That(_vm.Stanley, Is.False, "the way of the value found");
        Assert.That(_store.Guidance.IsPurePursuit, Is.False, "nothing changes before Use these values");
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(4.0));

        // Every value of both ways is kept: each way's run, then the comparison with the best of each.
        Assert.That(heard, Has.Count.EqualTo(3));
        Assert.That(heard[0].Get("stanley"), Is.EqualTo(1));
        Assert.That(heard[0].Get("ownMode"), Is.EqualTo(1));
        Assert.That(heard[1].Get("stanley"), Is.EqualTo(0));
        Assert.That(heard[1].Get("ownMode"), Is.EqualTo(0));
        Assert.That(heard[0].Tables["levels"].Rows.Count + heard[1].Tables["levels"].Rows.Count, Is.EqualTo(_vm.LevelsTried));
        var compare = heard[2];
        Assert.That(compare.Outcome, Is.EqualTo(CalibrationOutcomes.Found));
        Assert.That(compare.Get("bothModes"), Is.EqualTo(1));
        Assert.That(compare.Get("stanleyBefore"), Is.EqualTo(1));
        Assert.That(compare.Get("stanley"), Is.EqualTo(0));
        Assert.That(compare.Tables["bestOfEachMode"].Rows, Has.Count.EqualTo(2));
        Assert.That(compare.Notes, Has.Some.StartsWith("Chosen: back on the line quicker"));

        var found = System.Text.RegularExpressions.Regex.Match(_vm.ResultText, @"Pure Pursuit, Steer Response (\d+(?:\.\d+)?):");
        Assert.That(found.Success, Is.True, _vm.ResultText);
        double proposed = double.Parse(found.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

        _vm.AcceptCommand.Execute(null);
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Accepted), "taking it does not stop itself");
        Assert.That(_store.Guidance.IsPurePursuit, Is.True, "the better way steers from now on");
        Assert.That(_store.Guidance.GoalPointLookAheadHold, Is.EqualTo(proposed).Within(0.006));
        Assert.That(_store.Guidance.StanleyDistanceErrorGain, Is.EqualTo(0.8), "Stanley's values are left as they were");
        _config.Received(1).SaveProfiles("Maxxum", Arg.Any<string>());
        Assert.That(_vm.ResultText, Does.Contain("Pure Pursuit, Steer Response"));
        var taken = _store.Calibrations.Latest(CalibrationKinds.LineTune)!;
        Assert.That(taken.Outcome, Is.EqualTo(CalibrationOutcomes.Taken));
        Assert.That(taken.Get("stanley"), Is.EqualTo(0));
    }

    [Test]
    public void Both_modes_a_setting_changed_while_the_other_way_is_measured_stops_and_drops_everything()
    {
        var heard = new List<CalibrationRecord>();
        _store.Calibrations.Recorded += heard.Add;
        _vm.StartBothCommand.Execute(null);
        for (int i = 0; i < 18000 && _vm.Active; i++)
        {
            _vm.OnCycle(Cycle(), _track);
            if (_vm.Stanley) break;   // Stanley, the other way, is measured now
        }
        // Asserted, not assumed: a run that never got to the other way skipped the test, and the suite stayed
        // green with the setting change never tried (Sourcery on fork #541).
        Assert.That(_vm.Active && _vm.Stanley, Is.True, _vm.ResultText);
        _store.Guidance.GoalPointLookAheadHold = 3.3;
        Assert.That(_vm.Stage, Is.EqualTo(LineTuneStage.Stopped));
        Assert.That(_vm.ResultText, Does.Contain("A steering setting was changed"));
        Assert.That(_vm.Stanley, Is.False, "nothing was chosen: the way shown is his own again");
        _vm.AcceptCommand.Execute(null);
        Assert.That(_store.Guidance.IsPurePursuit, Is.True);
        Assert.That(_sim.Override, Is.Null);

        // The history says the same as the screen: Pure Pursuit's run found its value, the comparison was stopped
        // and chose nothing. It was kept as a value found, then dropped on the screen only (Sourcery on fork #541).
        var compare = heard.Single(r => r.Tables.ContainsKey("bestOfEachMode"));
        Assert.Multiple(() =>
        {
            Assert.That(heard.IndexOf(compare), Is.EqualTo(heard.Count - 1), "the comparison is kept last, once");
            Assert.That(compare.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(compare.Get("stanley"), Is.EqualTo(0), "no way chosen: the operator's own, not the one measured last");
            Assert.That(compare.Get("stanleyBefore"), Is.EqualTo(0));
            Assert.That(compare.Get("lookAheadHold"), Is.Null, "no value found is kept with it");
            Assert.That(heard.Where(r => r.Get("bothModes") == 1).Select(r => r.Outcome),
                Has.None.EqualTo(CalibrationOutcomes.Taken).And.None.EqualTo(CalibrationOutcomes.KeptOld));
        });
    }

    [Test]
    public void Both_modes_stopped_part_way_through_the_first_value_keeps_the_comparison_beside_its_run()
    {
        // Sourcery on fork #541: the first value had moved the line out and measured that move, so its run was kept
        // (the value unfinished), but the comparison counted only values finished and kept nothing beside it.
        var heard = new List<CalibrationRecord>();
        _store.Calibrations.Recorded += heard.Add;
        _vm.StartBothCommand.Execute(null);
        for (int i = 0; i < 6000 && _vm.Active && !_vm.Description.Contains("line moved back"); i++)
            _vm.OnCycle(Cycle(), _track);
        Assert.That(_vm.Active && _vm.LevelsTried == 0 && _vm.Description.Contains("line moved back"), Is.True,
            "the first value is on its move back: " + _vm.Description + " " + _vm.ResultText);

        _vm.StopCommand.Execute(null);

        Assert.That(heard, Has.Count.EqualTo(2), "the run, and the comparison it was part of");
        Assert.Multiple(() =>
        {
            Assert.That(heard[0].Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(heard[0].Tables["levels"].Rows, Has.Count.EqualTo(1));
            Assert.That(heard[0].Tables["levels"].Rows[0][2], Is.EqualTo(0), "the value was not finished");
            Assert.That(heard[1].Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(heard[1].Get("bothModes"), Is.EqualTo(1));
            Assert.That(heard[1].Tables["bestOfEachMode"].Rows, Has.Count.EqualTo(1), "only his own way was started");
            Assert.That(heard[1].Get("stanley"), Is.EqualTo(0));
        });
    }

    [Test]
    public void A_run_stopped_before_it_moved_the_line_keeps_nothing()
    {
        _vm.StartCommand.Execute(null);
        _vm.StopCommand.Execute(null);
        Assert.That(_store.Calibrations.Records, Is.Empty);
    }
}
