// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Models.Tests;

/// <summary>What a calibration measured, kept per vehicle profile with the time (fork only; Renato's rule of 30 Nov 2026).</summary>
[TestFixture]
public class CalibrationLogTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void A_record_is_stamped_with_the_time_and_the_vehicle_profile_in_use()
    {
        var store = new ConfigurationStore { ActiveVehicleProfileName = "Puma" };
        store.Calibrations.Clock = () => Noon;
        var heard = new List<CalibrationRecord>();
        store.Calibrations.Recorded += heard.Add;

        var r = store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.MaxSteeringAngle, CalibrationOutcomes.Set, "36 and 34")
            .Value("rightDeg", 36.04).Value("leftDeg", -34));

        Assert.Multiple(() =>
        {
            Assert.That(r.When, Is.EqualTo(Noon));
            Assert.That(r.Vehicle, Is.EqualTo("Puma"));
            Assert.That(heard, Is.EqualTo(new[] { r }), "every record is told, so it is written to the history file");
            Assert.That(store.Calibrations.Latest(CalibrationKinds.MaxSteeringAngle)?.Get("rightDeg"), Is.EqualTo(36.04));
            Assert.That(store.Calibrations.Latest(CalibrationKinds.CpdCircle), Is.Null);
        });
    }

    [Test]
    public void A_record_of_a_vehicle_no_longer_in_use_is_told_but_not_kept_with_this_ones()
    {
        // A run that ends as another vehicle profile is loaded names the vehicle it was measured on.
        var store = new ConfigurationStore { ActiveVehicleProfileName = "Maxxum" };
        var heard = new List<CalibrationRecord>();
        store.Calibrations.Recorded += heard.Add;

        store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.LineTune, CalibrationOutcomes.Stopped, "") { Vehicle = "Puma" });

        Assert.That(heard.Single().Vehicle, Is.EqualTo("Puma"));
        Assert.That(store.Calibrations.Records, Is.Empty);
    }

    [Test]
    public void The_latest_of_a_kind_can_be_asked_with_its_outcome()
    {
        var log = new CalibrationLog(() => "Puma");
        log.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Found, "first").Value("kp", 40));
        log.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.KeptOld, "kept").Value("kp", 20));

        Assert.That(log.Latest(CalibrationKinds.TuneSteering)!.Summary, Is.EqualTo("kept"));
        Assert.That(log.Latest(CalibrationKinds.TuneSteering, CalibrationOutcomes.Found)!.Get("kp"), Is.EqualTo(40));
    }

    [Test]
    public void Putting_another_vehicles_history_back_tells_nothing()
    {
        var log = new CalibrationLog(() => "Puma");
        int told = 0;
        log.Recorded += _ => told++;

        log.Replace(new[] { new CalibrationRecord(CalibrationKinds.RollZero, CalibrationOutcomes.Set, "") });

        Assert.That(told, Is.Zero, "a history read back is not written again");
        Assert.That(log.Records, Has.Count.EqualTo(1));
    }

    [Test]
    public void Memory_keeps_the_newest_records_only()
    {
        var log = new CalibrationLog(() => "Puma");
        for (int i = 0; i < CalibrationLog.Kept + 20; i++)
            log.Add(new CalibrationRecord(CalibrationKinds.WasZero, CalibrationOutcomes.Set, i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.That(log.Records, Has.Count.EqualTo(CalibrationLog.Kept));
        Assert.That(log.Records[0].Summary, Is.EqualTo("20"));
    }

    [Test]
    public void Another_vehicles_history_put_back_takes_the_place_of_the_records_kept()
    {
        // What is not on the disk yet is the history service's (Sourcery on fork #492: the model holds data only).
        var log = new CalibrationLog(() => "Puma");
        var first = log.Add(new CalibrationRecord(CalibrationKinds.RollZero, CalibrationOutcomes.Set, "first"));
        var other = new CalibrationRecord(CalibrationKinds.WasZero, CalibrationOutcomes.Set, "other") { Vehicle = "Maxxum" };

        log.Replace(new[] { other });

        Assert.That(log.Records, Is.EqualTo(new[] { other }));
        Assert.That(first.Vehicle, Is.EqualTo("Puma"));
    }

    [Test]
    public void A_number_that_is_no_number_is_left_out_and_a_table_cell_not_measured_is_NaN()
    {
        var r = new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Found, "")
            .Value("reactionS", double.NaN)
            .Value("still", true)
            .Row("wheelSpeed", new[] { "pwm", "rightDegS", "leftDegS" }, 80, 12.345678, double.PositiveInfinity)
            .Row("wheelSpeed", new[] { "ignored" }, 100, 20, 19)
            .Note("first line\n\nsecond line");

        Assert.Multiple(() =>
        {
            Assert.That(r.Values.ContainsKey("reactionS"), Is.False);
            Assert.That(r.Get("still"), Is.EqualTo(1));
            Assert.That(r.Tables["wheelSpeed"].Columns, Is.EqualTo(new[] { "pwm", "rightDegS", "leftDegS" }));
            Assert.That(r.Tables["wheelSpeed"].Rows[0][1], Is.EqualTo(12.3457));
            Assert.That(r.Tables["wheelSpeed"].Rows[0][2], Is.NaN);
            Assert.That(r.Tables["wheelSpeed"].Rows, Has.Count.EqualTo(2));
            Assert.That(r.Notes, Is.EqualTo(new[] { "first line", "second line" }));
        });
    }

    [Test]
    public void A_WAS_zero_keeps_the_reading_and_both_offsets()
    {
        var r = WasCalibration.ZeroRecord(CalibrationOutcomes.Set, "AutoSteer page", "Centre set.", 1.5, 120, 60, 40);

        Assert.That(r.Kind, Is.EqualTo(CalibrationKinds.WasZero));
        Assert.That(r.Get("angleReadDeg"), Is.EqualTo(1.5));
        Assert.That(r.Get("wasOffsetBefore"), Is.EqualTo(120));
        Assert.That(r.Get("wasOffset"), Is.EqualTo(60));
        Assert.That(r.Notes, Is.EqualTo(new[] { "From the AutoSteer page." }));
        Assert.That(WasCalibration.ZeroRecord(CalibrationOutcomes.NotSet, "Steer Wizard", "", 50, 120, null, 40).Get("wasOffset"), Is.Null);
    }
}
