// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Smart WAS's Apply (fork): the record keeps what the samples were taken in (the implement, the share working, the
/// speed, the samples left out on bends), and the service starts again with no samples, so Apply is not offered
/// again at once on the samples taken with the zero before (a tester pressed it four times in 17 s, 7 Dec 2026).
/// </summary>
[TestFixture]
public class SmartWasApplyTests
{
    private ConfigurationStore _store = null!;
    private ISmartWasCalibrationService _smartWas = null!;
    private IConfigurationService _config = null!;
    private IUdpCommunicationService _udp = null!;
    private SmartWasViewModel _vm = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        _store.AutoSteer.CountsPerDegree = 138;
        _store.AutoSteer.WasOffset = 3;
        _store.ActiveVehicleProfileName = "Maxxum 135";
        _store.ActiveToolProfileName = "Gaspardo Diretta";

        _config = Substitute.For<IConfigurationService>();
        _config.Store.Returns(_store);
        _udp = Substitute.For<IUdpCommunicationService>();
        _smartWas = Substitute.For<ISmartWasCalibrationService>();
        var dispatcher = Substitute.For<IUiDispatcher>();
        dispatcher.CheckAccess().Returns(true);

        Offer(new SmartWasSnapshot
        {
            IsCollecting = true,
            SampleCount = 1200,
            Mean = -1.42,
            Median = -1.45,
            StdDev = 0.3,
            RecommendedOffset = 1.45,
            Confidence = 85,
            HasValidCalibration = true,
            NotStraight = 340,
            NoFix = 25,
            SectionOnShare = 0.92,
            MeanSpeedMps = 6.7 / 3.6,
            CountsPerDegree = 138,
        });
        _vm = new SmartWasViewModel(_smartWas, _config, _udp, Substitute.For<IAutoSteerService>(), dispatcher);
    }

    // The service's snapshot, and what it hands over to apply.
    private void Offer(SmartWasSnapshot snap)
    {
        _smartWas.GetSnapshot().Returns(snap);
        _smartWas.TakeForApply(out Arg.Any<SmartWasSnapshot>()).Returns(x =>
        {
            x[0] = snap;
            return snap.HasValidCalibration;
        });
    }

    [Test]
    public void Apply_keeps_what_the_samples_were_taken_in_and_starts_again_with_no_samples()
    {
        Assert.That(_vm.ApplyCommand.CanExecute(null), Is.True);
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3 + (int)Math.Round(1.45 * 138)));
        _smartWas.Received(1).TakeForApply(out Arg.Any<SmartWasSnapshot>());
        _udp.Received(1).SendToModules(Arg.Any<byte[]>());
        _config.Received(1).SaveProfiles("Maxxum 135", "Gaspardo Diretta");

        var rec = _store.Calibrations.Latest(CalibrationKinds.SmartWas);
        Assert.That(rec, Is.Not.Null);
        Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
        Assert.That(rec.Values["sectionOnShare"], Is.EqualTo(0.92).Within(1e-9));
        Assert.That(rec.Values["meanSpeedKmh"], Is.EqualTo(6.7).Within(1e-3));
        Assert.That(rec.Values["leftOutNotStraight"], Is.EqualTo(340));
        Assert.That(rec.Values["leftOutNoFix"], Is.EqualTo(25), "the samples left out for the GPS fix, kept too");
        Assert.That(rec.Values["wasOffsetBefore"], Is.EqualTo(3));
        Assert.That(rec.Notes, Does.Contain("Tool profile: Gaspardo Diretta"));
        Assert.That(rec.Summary, Is.EqualTo(
            "Applied 1.45° from 1200 samples (92 % with a section on, 6.7 km/h, 340 left out where the path was not " +
            "straight, 25 left out for a poor GPS fix): WAS offset 3 -> 203."));
    }

    [Test]
    public void With_no_section_control_the_share_is_left_out_of_the_record()
    {
        Offer(new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = 300, Median = 0.2, RecommendedOffset = -0.2, Confidence = 60,
            HasValidCalibration = true, NotStraight = 0, SectionOnShare = double.NaN, MeanSpeedMps = 2.0,
            CountsPerDegree = 138,
        });
        _vm.ApplyCommand.Execute(null);

        var rec = _store.Calibrations.Latest(CalibrationKinds.SmartWas)!;
        Assert.That(rec.Values.ContainsKey("sectionOnShare"), Is.False);
        Assert.That(rec.Summary, Does.StartWith("Applied -0.20° from 300 samples (7.2 km/h, 0 left out"));
        Assert.That(rec.Summary, Does.Not.Contain("GPS fix"), "none left out for the fix: not said");
        Assert.That(rec.Values["leftOutNoFix"], Is.EqualTo(0));
    }

    // The offset is turned into counts by the set-up the samples were taken in, which the take checked, never by a
    // value read before the take (Sourcery on fork #657).
    [Test]
    public void Apply_turns_the_offset_into_counts_by_the_set_up_handed_over()
    {
        Offer(new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = 600, Median = -1.45, RecommendedOffset = 1.45, Confidence = 80,
            HasValidCalibration = true, SectionOnShare = 1, MeanSpeedMps = 2.0, CountsPerDegree = 100,
        });
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3 + 145));
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.SmartWas)!.Values["countsPerDegree"], Is.EqualTo(100));
    }

    // Nothing handed over (none valid, or of another set-up): nothing is written, sent or saved.
    [Test]
    public void Apply_with_nothing_handed_over_changes_nothing()
    {
        _smartWas.TakeForApply(out Arg.Any<SmartWasSnapshot>()).Returns(false);
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3));
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.SmartWas), Is.Null);
        _udp.DidNotReceive().SendToModules(Arg.Any<byte[]>());
        _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>());
    }

    // The set-up handed over with a scale that is no number or infinite: the WAS zero is left as it was (Sourcery on
    // fork #657).
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void Apply_of_a_set_up_whose_scale_gives_no_usable_zero_changes_nothing(double cpd)
    {
        Offer(new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = 600, Median = -1.45, RecommendedOffset = 1.45, Confidence = 80,
            HasValidCalibration = true, SectionOnShare = 1, MeanSpeedMps = 2.0, CountsPerDegree = cpd,
        });
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3));
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.SmartWas), Is.Null);
        _udp.DidNotReceive().SendToModules(Arg.Any<byte[]>());
        _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>());
    }

    // The module measured the angles with the counts per degree PGN 252 carries, a whole number from 1 to 255, so the
    // correction is turned into counts by that one: a setting of 110.6 goes out as 111.
    [TestCase(110.6, 111)]
    [TestCase(255.0, 255)]
    [TestCase(1.0, 1)]
    public void Apply_turns_the_offset_into_counts_by_the_scale_pgn_252_carries(double cpd, int sent)
    {
        _store.AutoSteer.CountsPerDegree = cpd;
        Offer(new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = 600, Median = -2.0, RecommendedOffset = 2.0, Confidence = 80,
            HasValidCalibration = true, SectionOnShare = 1, MeanSpeedMps = 2.0, CountsPerDegree = cpd,
        });
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3 + 2 * sent));
    }

    // A set-up handed over whose scale takes the new zero past what the setting takes (the panel's ±4000, inside what
    // PGN 252 carries), though the one in use did not: a guard, as the take hands over only the set-up in use. The WAS
    // zero is left as it was.
    [Test]
    public void Apply_of_a_set_up_whose_scale_takes_the_zero_past_what_the_setting_takes_changes_nothing()
    {
        _store.AutoSteer.CountsPerDegree = 1;
        _store.AutoSteer.WasOffset = 3990;
        Offer(new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = 600, Median = -1.45, RecommendedOffset = 1.45, Confidence = 80,
            HasValidCalibration = true, SectionOnShare = 1, MeanSpeedMps = 2.0, CountsPerDegree = 255,
        });
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3990));
        _udp.DidNotReceive().SendToModules(Arg.Any<byte[]>());
        _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>());
    }

    // A WAS zero so near the end of what the setting takes that a valid correction could take it past: refused before
    // the calibration is taken, so it is still there once the zero is put right (Sourcery on fork #657: taken, then
    // refused, it was lost and had to be measured again).
    [TestCase(3995)]
    [TestCase(-3995)]
    public void Apply_with_a_zero_a_correction_could_take_past_what_the_setting_takes_takes_nothing(int wasOffset)
    {
        _store.AutoSteer.WasOffset = wasOffset;
        _vm.ApplyCommand.Execute(null);

        _smartWas.DidNotReceive().TakeForApply(out Arg.Any<SmartWasSnapshot>());
        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(wasOffset));
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.SmartWas), Is.Null);
        _udp.DidNotReceive().SendToModules(Arg.Any<byte[]>());
    }

    // On the real service: pressed twice, the calibration is applied once (Sourcery on fork #657).
    [Test]
    public void Apply_pressed_twice_applies_once()
    {
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.IsEngaged.Returns(true);
        // A clock of its own, a tenth of a second a fix: on the machine's clock a pause of the test run over a second
        // between two fixes is a gap, and would leave readings out (Sourcery on fork #657).
        var clock = new TestClock();
        var service = new SmartWasCalibrationService(autoSteer, _store, clock: clock);
        var dispatcher = Substitute.For<IUiDispatcher>();
        dispatcher.CheckAccess().Returns(true);
        var vm = new SmartWasViewModel(service, _config, _udp, autoSteer, dispatcher);

        service.Start();
        double north = 0;
        var rng = new Random(11);
        for (int i = 0; i < 900; i++)
        {
            north += 0.2;
            clock.AdvanceSeconds(0.1);
            service.AddPosition(0, north, true);
            if (north > 11)
                service.AddSample(-1.0 + 0.15 * (rng.NextDouble() - 0.5), 1.5, 0.05);
        }
        for (int i = 0; i < 60; i++) { north += 0.2; clock.AdvanceSeconds(0.1); service.AddPosition(0, north, true); }
        Assert.That(vm.HasValidCalibration, Is.True);

        vm.ApplyCommand.Execute(null);
        int once = _store.AutoSteer.WasOffset;
        Assert.That(once, Is.Not.EqualTo(3));
        Assert.That(vm.HasValidCalibration, Is.False, "the screen is told at once");
        vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(once));
        Assert.That(_store.Calibrations.Records.Count(r => r.Kind == CalibrationKinds.SmartWas), Is.EqualTo(1));
    }

    // A snapshot published late, older than the one shown, is left: it would bring back Apply on the samples let go.
    [Test]
    public void An_older_snapshot_arriving_after_a_newer_one_is_left()
    {
        _smartWas.SnapshotChanged += Raise.Event<EventHandler<SmartWasSnapshot>>(_smartWas,
            new SmartWasSnapshot { Version = 10, SampleCount = 0, HasValidCalibration = false, IsCollecting = true });
        _smartWas.SnapshotChanged += Raise.Event<EventHandler<SmartWasSnapshot>>(_smartWas,
            new SmartWasSnapshot { Version = 9, SampleCount = 800, HasValidCalibration = true, IsCollecting = true });

        Assert.That(_vm.SampleCount, Is.EqualTo(0));
        Assert.That(_vm.HasValidCalibration, Is.False);

        _smartWas.SnapshotChanged += Raise.Event<EventHandler<SmartWasSnapshot>>(_smartWas,
            new SmartWasSnapshot { Version = 11, SampleCount = 5, IsCollecting = true });
        Assert.That(_vm.SampleCount, Is.EqualTo(5));
    }

    // The readings told apart by the work switch (fork, 9 Dec 2026): Apply puts the tractor's zero in the WAS offset and
    // the implement's angle in work in the tool profile in use, and the record keeps both.
    private void OfferSplit(bool zero, bool trim)
    {
        var snap = new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = zero ? 420 : 40, Median = 0.15, RecommendedOffset = -0.15, Confidence = 80,
            HasValidCalibration = zero, NotStraight = 12, SectionOnShare = 0.5, MeanSpeedMps = 1.5, CountsPerDegree = 138,
            Splits = true, WorkSampleCount = 760, WorkMedian = 1.55, WorkStdDev = 0.2, RecommendedTrim = 1.403,
            TrimConfidence = 77, HasValidTrim = trim, Settling = 31,
        };
        _smartWas.GetSnapshot().Returns(snap);
        _smartWas.TakeForApply(out Arg.Any<SmartWasSnapshot>()).Returns(x =>
        {
            x[0] = snap;
            return zero || trim;
        });
        _smartWas.SnapshotChanged += Raise.Event<EventHandler<SmartWasSnapshot>>(_smartWas, snap);
    }

    [Test]
    public void Apply_with_both_puts_the_tractors_zero_in_the_WAS_offset_and_the_implements_angle_in_the_tool()
    {
        OfferSplit(zero: true, trim: true);
        Assert.That(_vm.HasValidTrim, Is.True);
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3 + (int)Math.Round(-0.15 * 138)));
        Assert.That(_store.Tool.SteerTrimInWork, Is.EqualTo(1.40).Within(1e-9), "rounded to what the setting shows");
        _config.Received(1).SaveProfiles("Maxxum 135", "Gaspardo Diretta");

        var rec = _store.Calibrations.Latest(CalibrationKinds.SmartWas)!;
        Assert.That(rec.Values["wasZeroApplied"], Is.EqualTo(1));
        Assert.That(rec.Values["trimApplied"], Is.EqualTo(1));
        Assert.That(rec.Values["workSamples"], Is.EqualTo(760));
        Assert.That(rec.Values["recommendedTrimDeg"], Is.EqualTo(1.403).Within(1e-9));
        Assert.That(rec.Values["trimBeforeDeg"], Is.EqualTo(0));
        Assert.That(rec.Values["trimDeg"], Is.EqualTo(1.40).Within(1e-9));
        Assert.That(rec.Values["leftOutSettling"], Is.EqualTo(31));
        Assert.That(rec.Summary, Does.StartWith("Applied -0.15° from 420 samples lifted ("));
        Assert.That(rec.Summary, Does.EndWith(
            "WAS offset 3 -> -18; steer angle in work 0.00° -> 1.40° from 760 samples in work."));
    }

    [Test]
    public void The_angle_in_work_alone_is_never_applied()
    {
        // The service never gives it without the zero (Sourcery on fork #662: measured against a zero only assumed right,
        // a later Apply of the zero left it off); the view model does not apply it alone either.
        OfferSplit(zero: false, trim: true);
        Assert.That(_vm.ApplyCommand.CanExecute(null), Is.False, "not offered on the implement's angle alone");
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3), "kept");
        Assert.That(_store.Tool.SteerTrimInWork, Is.EqualTo(0), "kept");
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.SmartWas), Is.Null);
    }

    [Test]
    public void Apply_with_only_the_tractors_zero_leaves_the_implements_angle()
    {
        _store.Tool.SteerTrimInWork = 0.9;
        OfferSplit(zero: true, trim: false);
        _vm.ApplyCommand.Execute(null);

        Assert.That(_store.AutoSteer.WasOffset, Is.EqualTo(3 + (int)Math.Round(-0.15 * 138)));
        Assert.That(_store.Tool.SteerTrimInWork, Is.EqualTo(0.9), "the angle in work is a difference: the zero moves both");
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.SmartWas)!.Values["trimApplied"], Is.EqualTo(0));
    }
}
