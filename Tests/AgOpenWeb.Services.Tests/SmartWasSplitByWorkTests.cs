// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Smart WAS with the readings told apart by the work switch (fork only, 9 Dec 2026): lifted they are the tractor's and
/// give the WAS zero, in work the implement's and give its own steer angle in work, just after a change neither. On a
/// tester's Maxxum the wheels went straight at 0.15° lifted and at 1.4° sowing, and a zero learned from both mixed left
/// the tractor beside its line both ways.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton
public class SmartWasSplitByWorkTests
{
    private sealed class WorkState : ISteerTrimState
    {
        public SteerWork Work { get; set; } = SteerWork.Lifted;
        public double AppliedDeg => 0;
    }

    private IAutoSteerService _autoSteer = null!;
    private SmartWasCalibrationService _service = null!;
    private TestClock _clock = null!;
    private WorkState _work = null!;
    private double _north;

    private const double Step = 0.2;
    private const double StraightHalf = SmartWasCalibrationService.StraightHalfM;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        ConfigurationStore.Instance.Tool.IsWorkSwitchEnabled = true;
        _autoSteer = Substitute.For<IAutoSteerService>();
        _autoSteer.IsEngaged.Returns(true);
        _clock = new TestClock();
        _work = new WorkState();
        _service = new SmartWasCalibrationService(_autoSteer, ConfigurationStore.Instance, clock: _clock, trim: _work);
        _service.Start();
        _north = 0;
        Drive(StraightHalf + 1);
    }

    private void Drive(double metres)
    {
        for (double m = 0; m < metres; m += Step)
        {
            _north += Step;
            _clock.AdvanceSeconds(0.1);
            _service.AddPosition(0, _north, true);
        }
    }

    // count readings around the angle given (a small spread, so the statistics read as a normal one), as the work
    // switch says; then on until each is judged.
    private void Feed(int count, double angle, SteerWork work)
    {
        _work.Work = work;
        var rng = new Random(count + (int)(angle * 100));
        for (int i = 0; i < count; i++)
        {
            _north += Step;
            _clock.AdvanceSeconds(0.1);
            _service.AddPosition(0, _north, true);
            double u1 = 1.0 - rng.NextDouble(), u2 = 1.0 - rng.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            _service.AddSample(angle + 0.1 * z, 1.5, 0.05);
        }
        Drive(StraightHalf + 1);
    }

    [Test]
    public void Lifted_readings_give_the_WAS_zero_and_those_in_work_the_implements_angle_relative_to_it()
    {
        Feed(400, 0.15, SteerWork.Lifted);
        Feed(600, 1.55, SteerWork.InWork);

        var snap = _service.GetSnapshot();
        Assert.That(snap.Splits, Is.True);
        Assert.That(snap.SampleCount, Is.EqualTo(400), "the tractor's");
        Assert.That(snap.WorkSampleCount, Is.EqualTo(600), "the implement's");
        Assert.That(snap.Median, Is.EqualTo(0.15).Within(0.03));
        Assert.That(snap.RecommendedOffset, Is.EqualTo(-0.15).Within(0.03), "the zero from the lifted ones only");
        Assert.That(snap.HasValidCalibration, Is.True);
        Assert.That(snap.WorkMedian, Is.EqualTo(1.55).Within(0.03));
        Assert.That(snap.RecommendedTrim, Is.EqualTo(1.40).Within(0.04), "in work less lifted");
        Assert.That(snap.HasValidTrim, Is.True);
    }

    [Test]
    public void The_angle_in_work_is_valid_only_with_the_zero_from_the_lifted_ones()
    {
        Feed(50, 0.15, SteerWork.Lifted);
        Feed(600, 1.4, SteerWork.InWork);

        var snap = _service.GetSnapshot();
        Assert.That(snap.HasValidCalibration, Is.False, "50 lifted readings give no zero");
        Assert.That(snap.RecommendedTrim, Is.EqualTo(1.4).Within(0.03), "shown against the zero in use");
        Assert.That(snap.HasValidTrim, Is.False,
            "taken against a zero only assumed right, a later Apply of the zero left it off (Sourcery on fork #662)");
        Assert.That(_service.TakeForApply(out _), Is.False, "nothing to apply");

        Feed(300, 0.15, SteerWork.Lifted);
        snap = _service.GetSnapshot();
        Assert.That(snap.HasValidCalibration, Is.True);
        Assert.That(snap.RecommendedTrim, Is.EqualTo(1.25).Within(0.04), "in work less lifted");
        Assert.That(snap.HasValidTrim, Is.True);
        Assert.That(_service.TakeForApply(out var taken), Is.True);
        Assert.That(taken.HasValidCalibration && taken.HasValidTrim, Is.True, "both in one Apply");
    }

    [Test]
    public void The_angle_in_works_confidence_weighs_its_size_against_what_the_setting_takes()
    {
        Feed(600, 0.0, SteerWork.Lifted);
        Feed(600, 4.5, SteerWork.InWork);

        var snap = _service.GetSnapshot();
        Assert.That(snap.RecommendedTrim, Is.EqualTo(4.5).Within(0.04));
        // The same fit and count: the zero's size (about 0) scores near 1 of its 20 points, the angle's 4.5° of 5° 0.1
        // of them (of 10°, the WAS zero's limit, 0.55: Sourcery on fork #662).
        Assert.That(snap.TrimConfidence, Is.LessThan(snap.Confidence - 13));
    }

    [Test]
    public void Readings_just_after_the_implement_went_in_or_out_are_left_out_and_counted()
    {
        Feed(120, 0.9, SteerWork.Settling);
        var snap = _service.GetSnapshot();
        Assert.That(snap.SampleCount + snap.WorkSampleCount, Is.EqualTo(0));
        Assert.That(snap.Settling, Is.EqualTo(120));
    }

    [Test]
    public void Without_the_extra_or_a_work_switch_every_reading_is_the_tractors_as_before()
    {
        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.SteerTrim;
        _service.Reset();
        _work.Work = SteerWork.NotSplit;
        Drive(StraightHalf + 1); // the path starts again with the readings
        Feed(300, 0.15, SteerWork.NotSplit);
        Feed(300, 1.55, SteerWork.NotSplit);

        var snap = _service.GetSnapshot();
        Assert.That(snap.Splits, Is.False);
        Assert.That(snap.SampleCount, Is.EqualTo(600));
        Assert.That(snap.WorkSampleCount, Is.EqualTo(0));
        Assert.That(snap.Settling, Is.EqualTo(0));
        Assert.That(snap.HasValidTrim, Is.False);
    }

    [TestCase("active low")]
    [TestCase("from the implement's board")]
    public void The_work_switch_read_the_other_way_or_from_another_source_starts_again(string change)
    {
        Feed(300, 0.15, SteerWork.Lifted);
        Assert.That(_service.GetSnapshot().SampleCount, Is.EqualTo(300));

        var store = ConfigurationStore.Instance;
        if (change == "active low") store.Tool.IsWorkSwitchActiveLow = !store.Tool.IsWorkSwitchActiveLow;
        else
        {
            store.Connections.ImplementGpsEnabled = true;
            store.Connections.ImplementGpsWorkSwitch = true;
        }
        Drive(StraightHalf + 1); // the path starts again with the readings
        Feed(10, 0.15, SteerWork.Lifted);
        Assert.That(_service.GetSnapshot().SampleCount, Is.EqualTo(10),
            "read the other way, the readings kept would be on the wrong side (Sourcery on fork #662)");
    }

    [Test]
    public void Readings_while_the_angle_added_eases_out_are_left_out_even_when_not_told_apart()
    {
        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.SteerTrim;
        Drive(StraightHalf + 1); // the path starts again with the readings
        Feed(30, 0.9, SteerWork.Settling); // the trim just switched off: what was added still easing out
        Feed(250, 0.15, SteerWork.NotSplit);

        var snap = _service.GetSnapshot();
        Assert.That(snap.Splits, Is.False);
        Assert.That(snap.SampleCount, Is.EqualTo(250));
        Assert.That(snap.Settling, Is.EqualTo(30));
    }

    [Test]
    public void The_extra_switched_mid_way_starts_again()
    {
        Feed(300, 0.15, SteerWork.Lifted);
        Assert.That(_service.GetSnapshot().SampleCount, Is.EqualTo(300));

        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.SteerTrim;
        Drive(StraightHalf + 1); // the path starts again with the readings
        Feed(10, 0.15, SteerWork.NotSplit);
        var snap = _service.GetSnapshot();
        Assert.That(snap.Splits, Is.False);
        Assert.That(snap.SampleCount, Is.EqualTo(10), "the readings told apart were let go");
    }

    [Test]
    public void The_service_given_no_work_state_never_tells_them_apart()
    {
        var plain = new SmartWasCalibrationService(_autoSteer, ConfigurationStore.Instance, clock: _clock);
        plain.Start();
        Assert.That(plain.GetSnapshot().Splits, Is.False);
    }
}
