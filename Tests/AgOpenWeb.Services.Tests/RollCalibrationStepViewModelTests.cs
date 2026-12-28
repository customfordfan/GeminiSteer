// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels.Wizards.SteerWizard;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Pins the Zero-Roll button semantics in the wizard's roll calibration
/// step. <c>LiveRoll</c> is the post-calibration angle published by the
/// NMEA parser (raw is already inverted if needed and the existing
/// <c>RollZero</c> has already been subtracted). A second Zero-Roll
/// press at a non-zero tilt must accumulate against the prior offset,
/// not replace it — same shape as the WAS bug from PR #385 F/G.
///
/// Unlike WAS, the invert sign is already baked into LiveRoll upstream,
/// so the Zero formula is plain addition rather than the WAS sign-aware
/// accumulator.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class RollCalibrationStepViewModelTests
{
    private IConfigurationService _configService = null!;
    private ConfigurationStore _store = null!;
    private IAutoSteerService _autoSteer = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);

        _configService = Substitute.For<IConfigurationService>();
        _configService.Store.Returns(_store);

        _autoSteer = Substitute.For<IAutoSteerService>();
    }

    private RollCalibrationStepViewModel NewStep() =>
        new(_configService, _autoSteer) { IsActive = true };

    /// <summary>The parser publishes this post-calibration roll, as one state update (fork: with the roll as sent that
    /// gives it with the settings in force, as the AutoSteer service's snapshot carries it).</summary>
    private void GivenRoll(double roll) =>
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer, new VehicleStateSnapshot
        {
            Roll = roll, RollRead = true,
            RollSent = _store.Ahrs.IsRollInvert ? -(roll + _store.Ahrs.RollZero) : roll + _store.Ahrs.RollZero,
        });

    [Test]
    public void ZeroRoll_AppliedTwiceAtDifferentTilts_LandsAtZero()
    {
        // Press 1: raw=3°, IsRollInvert=false, RollZero=0.
        // LiveRoll reads (3 - 0) = 3°. Press should set RollZero=3, so
        // next LiveRoll would read (3 - 3) = 0°.
        _store.Ahrs.IsRollInvert = false;
        _store.Ahrs.RollZero = 0;
        var step = NewStep();
        GivenRoll(3.0);

        ((ICommand)step.ZeroRollCommand).Execute(null);

        Assert.That(step.RollZero, Is.EqualTo(3.0));

        // Simulate the host applying the new RollZero (live propagation
        // writes RollZero into ConfigStore.Ahrs immediately in the
        // production code path) and the operator tilting another 2°:
        // raw=5°, parser publishes LiveRoll = (5 - 3) = 2°.
        _store.Ahrs.RollZero = step.RollZero;
        GivenRoll(0.0); // the parser applied the new zero
        GivenRoll(2.0);

        ((ICommand)step.ZeroRollCommand).Execute(null);

        // Accumulator: 3 + 2 = 5. The naive replacement would have left
        // 2 here and the operator would still see a 3° drift on screen.
        Assert.That(step.RollZero, Is.EqualTo(5.0),
            "Second Zero-Roll press must accumulate against the prior offset");
    }

    [Test]
    public void ZeroRoll_WithInvertOn_AppliedTwice_LandsAtZero()
    {
        // Confirms the invert sign is baked into LiveRoll upstream:
        // ZeroRoll itself doesn't need a sign flip; it adds whatever
        // LiveRoll says, and the parser's invert handling keeps the
        // arithmetic correct.
        _store.Ahrs.IsRollInvert = true;
        _store.Ahrs.RollZero = 0;
        var step = NewStep();
        // Raw=-3° with invert -> live = (-(-3)) - 0 = 3°.
        GivenRoll(3.0);

        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(step.RollZero, Is.EqualTo(3.0));

        // Operator tilts further; parser publishes 2°.
        _store.Ahrs.RollZero = step.RollZero;
        GivenRoll(0.0); // the parser applied the new zero
        GivenRoll(2.0);

        ((ICommand)step.ZeroRollCommand).Execute(null);

        Assert.That(step.RollZero, Is.EqualTo(5.0),
            "Invert is handled upstream — accumulator must still be plain addition");
    }

    [Test]
    public void ZeroRoll_OnLevelGround_KeepsOffsetStable()
    {
        // Edge case: pressing Zero when already level (LiveRoll == 0)
        // must preserve the existing calibration rather than wipe it.
        _store.Ahrs.IsRollInvert = false;
        _store.Ahrs.RollZero = 1.5;
        var step = NewStep();
        GivenRoll(0.0);

        ((ICommand)step.ZeroRollCommand).Execute(null);

        Assert.That(step.RollZero, Is.EqualTo(1.5),
            "Zero-Roll at level must preserve the existing offset, not zero it");
    }

    [Test]
    public void ZeroRoll_without_the_turn_round_service_waits_for_a_roll_read_not_a_fix_with_none()
    {
        // Sourcery on fork #674: every state update counted as a roll read since the step was shown (or since the zero or
        // Invert roll changed), and a fix with no roll in it reads 0°: Zero Roll took that 0° as the level.
        _store.Ahrs.RollZero = 0.5;
        var step = NewStep();
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 0, RollRead = false });

        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.Multiple(() =>
        {
            Assert.That(step.RollZero, Is.EqualTo(0.5), "not changed");
            Assert.That(step.TestResult, Is.EqualTo("No roll heard from the GPS or the IMU in the last second."));
            Assert.That(_store.Calibrations.Latest(AgOpenWeb.Models.Calibration.CalibrationKinds.RollZero), Is.Null);
        });

        GivenRoll(1.25);
        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(step.RollZero, Is.EqualTo(1.75), "a roll read is taken");
    }

    [Test]
    public void ZeroRoll_without_the_turn_round_service_does_not_add_a_roll_calibrated_before_a_change_handed_over_after_it()
    {
        // Sourcery on fork #674: a state made with the roll zero before a change, handed over after the change had reset
        // the count of readings, counted as a reading with the new zero, and its old roll was added to it
        _store.Ahrs.RollZero = 0;
        var step = NewStep();
        _store.Ahrs.RollZero = 2.0;   // set by something else (a profile loaded, Zero Now)
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 0.8, RollRead = true, RollSent = 0.8 });   // calibrated with the zero 0

        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(2.0), "not 2.8");
            Assert.That(step.TestResult, Does.StartWith("No roll read yet"));
        });

        GivenRoll(-1.2);   // the same tractor read with the zero 2.0
        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.8).Within(1e-9));
    }

    [Test]
    public void ZeroRoll_without_the_turn_round_service_does_not_take_a_state_made_before_the_one_kept()
    {
        // Sourcery on fork #674: the AutoSteer service makes its states on the GPS thread and on the PGN 253 receive
        // threads, and one made first, handed over after a later one, put its older roll in the later one's place
        _store.Ahrs.RollZero = 0;
        var step = NewStep();
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 1.5, RollRead = true, RollSent = 1.5, Number = 8 });
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 0.4, RollRead = true, RollSent = 0.4, Number = 7 });   // made first

        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(1.5).Within(1e-9), "the newer state's roll, not 0.4");
    }

    [Test]
    public void ZeroRoll_without_the_turn_round_service_does_not_add_a_roll_from_before_the_gps_went_silent()
    {
        // Sourcery's nineteenth review on fork #674: the reading kept stayed the tractor's after the GPS and the IMU went
        // silent, whether a newer state came with no roll or none came at all
        _store.Ahrs.RollZero = 0;
        var step = NewStep();
        long now = 5_000;
        step.TickClock = () => now;
        GivenRoll(1.5);
        now += RollCalibrationStepViewModel.RollFreshMs + 1;   // no state since: the GPS silent

        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.Zero, "a roll a second old is not added");
            Assert.That(step.TestResult, Is.EqualTo("No roll heard from the GPS or the IMU in the last second."));
        });

        GivenRoll(1.5);
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 0, RollRead = false });   // a newer state with no roll in it
        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(_store.Ahrs.RollZero, Is.Zero, "the roll before a state that carried none is not added");

        GivenRoll(1.5);
        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(1.5).Within(1e-9), "a roll just read is");
    }

    [Test]
    public void ZeroRoll_without_the_turn_round_service_ages_a_roll_from_when_it_came_not_from_when_the_state_did()
    {
        // Sourcery's twenty-first review on fork #674: a state made with the GPS silent (a PGN 253 switch change) carries
        // the last fix's roll up to a second old; stamped as the state was handed over, it was taken for a second more
        _store.Ahrs.RollZero = 0;
        var step = NewStep();
        long now = 5_000;
        step.TickClock = () => now;
        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 1.5, RollRead = true, RollSent = 1.5, Number = 3, RollAgeMs = 800 });
        now += 300;   // the roll 1.1 s old, the state 0.3 s

        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.Zero, "a roll more than a second old is not added");
            Assert.That(step.TestResult, Is.EqualTo("No roll heard from the GPS or the IMU in the last second."));
        });

        _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer,
            new VehicleStateSnapshot { Roll = 1.5, RollRead = true, RollSent = 1.5, Number = 4, RollAgeMs = 600 });
        now += 300;   // the roll 0.9 s old
        ((ICommand)step.ZeroRollCommand).Execute(null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(1.5).Within(1e-9), "a roll under a second old is");
    }

    [Test]
    public void ZeroRoll_is_kept_in_the_calibration_history_with_the_reading()
    {
        _store.Ahrs.RollZero = 0.5;
        var step = NewStep();
        GivenRoll(1.25);

        ((ICommand)step.ZeroRollCommand).Execute(null);

        var r = _store.Calibrations.Latest(AgOpenWeb.Models.Calibration.CalibrationKinds.RollZero)!;
        Assert.That(r.Get("rollReadDeg"), Is.EqualTo(1.25));
        Assert.That(r.Get("rollZeroBefore"), Is.EqualTo(0.5));
        Assert.That(r.Get("rollZero"), Is.EqualTo(1.75));
    }
}
