// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Gps;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The simulator drives the tractor the profile describes (fork only; Renato, 5 Dec 2026: "the simulator must
/// use the values entered, not arbitrary ones"). AgOpenGPS's CSim turned every tractor as one of a 2 m wheelbase
/// with its degrees 5 % short, turned its wheels up to 180 degrees a second, and moved the GPS fix as if it were
/// the rear axle: the Maxxum (2.7 m, 23 degrees) turned on 5.0 m in the simulator and on 6.4 m in the field, so a
/// 4.3 m U-turn looked right in the simulator and ran 2.8 m wide on the tractor.
/// </summary>
[TestFixture]
public class GpsSimulationProfileTests
{
    private static readonly Wgs84 Start = new(39.5, -8.2);
    private const double Dt = 1.0 / 30.0;

    private static ConfigurationStore Tractor(double wheelbase, double maxSteer, double wheelSpeed = 0,
        double antennaAhead = 0, double antennaRight = 0)
    {
        var c = new ConfigurationStore();
        c.Vehicle.Wheelbase = wheelbase;
        c.Vehicle.MaxSteerAngle = maxSteer;
        c.AutoSteer.WheelSpeedDegS = wheelSpeed;
        c.Vehicle.AntennaPivot = antennaAhead;
        c.Vehicle.AntennaOffset = antennaRight;
        return c;
    }

    /// <summary>The radius the rear axle turns on with the wheels held at <paramref name="steer"/> (metres), and
    /// the same measured on the fixes sent, from a circle's worth of each.</summary>
    private static (double Pivot, double Fix) Circle(GpsSimulationService sim, double steer, double kmh = 5)
    {
        sim.Initialize(Start);
        sim.StepDistance = kmh / 40.0;
        Wgs84 fix = Start;
        sim.GpsDataUpdated += (_, e) => fix = e.Data.Position;
        for (int i = 0; i < 300; i++) sim.Tick(steer, Dt); // ten seconds: the wheels are where they were asked
        var plane = new LocalPlane(Start, new SharedFieldProperties());
        var pivots = new List<GeoCoord>();
        var fixes = new List<GeoCoord>();
        double turned = 0, last = sim.HeadingRadians;
        while (Math.Abs(turned) < 2 * Math.PI)
        {
            sim.Tick(steer, Dt);
            turned += Math.IEEERemainder(sim.HeadingRadians - last, 2 * Math.PI);
            last = sim.HeadingRadians;
            pivots.Add(plane.ConvertWgs84ToGeoCoord(sim.CurrentPosition));
            fixes.Add(plane.ConvertWgs84ToGeoCoord(fix));
        }
        return (Radius(pivots), Radius(fixes));
    }

    // A circle's radius from points round all of it: the mean distance from their centroid.
    private static double Radius(List<GeoCoord> points)
    {
        double e = 0, n = 0;
        foreach (var p in points) { e += p.Easting; n += p.Northing; }
        e /= points.Count; n /= points.Count;
        double r = 0;
        foreach (var p in points) r += Math.Sqrt((p.Easting - e) * (p.Easting - e) + (p.Northing - n) * (p.Northing - n));
        return r / points.Count;
    }

    [TestCase(2.7, 23, 6.36)]   // the Maxxum
    [TestCase(2.7, 42, 3.00)]   // the Maxxum at its wheels' stop
    [TestCase(3.1, 35, 4.43)]   // a longer tractor
    [TestCase(1.5, 30, 2.60)]   // a short one
    public void The_tractor_turns_on_its_own_wheelbase_and_angle(double wheelbase, double steer, double radius)
    {
        var sim = new GpsSimulationService(Tractor(wheelbase, steer));

        var (pivot, _) = Circle(sim, steer);

        Assert.That(radius, Is.EqualTo(wheelbase / Math.Tan(steer * Math.PI / 180)).Within(0.005), "the case's own sum");
        Assert.That(pivot, Is.EqualTo(radius).Within(radius * 0.01), "the rear axle turns on wheelbase / tan(angle)");
    }

    [Test]
    public void A_simulator_with_no_configuration_turns_as_AgOpenGPSs_CSim()
    {
        // CSim: a 2 m wheelbase and 0.0165329252 for a degree; the tests that compare the steering with AgOpenGPS's
        // build theirs so.
        var (csim, fix) = Circle(new GpsSimulationService(), 23);
        double expected = 2.0 / Math.Tan(23 * 0.0165329252);

        Assert.That(csim, Is.EqualTo(expected).Within(expected * 0.01));
        Assert.That(fix, Is.EqualTo(csim).Within(1e-6), "the point moved is the fix");
        Assert.That(csim, Is.LessThan(5.1), "5.0 m where the Maxxum needs 6.4: what hid the U-turn of 5 Dec");
    }

    [TestCase(20, 20)]     // as Tune steering measured it
    [TestCase(45, 45)]
    [TestCase(0, 15)]      // not measured: what the U-turn warning assumes (under 0 or no number: refused by the store)
    public void The_wheels_turn_at_the_tractors_wheel_speed(double setting, double degreesASecond)
    {
        var sim = new GpsSimulationService(Tractor(2.7, 40, wheelSpeed: setting));
        sim.Initialize(Start);
        double wheels = double.NaN;
        sim.GpsDataUpdated += (_, e) => wheels = e.Data.SteerAngleDegrees;

        for (int i = 0; i < 15; i++) sim.Tick(35, Dt); // half a second

        Assert.That(wheels, Is.EqualTo(Math.Min(35, degreesASecond / 2)).Within(1e-9));
        for (int i = 0; i < 90; i++) sim.Tick(35, Dt);
        Assert.That(wheels, Is.EqualTo(35).Within(1e-9), "and stop where they were asked");
        for (int i = 0; i < 15; i++) sim.Tick(-35, Dt);
        Assert.That(wheels, Is.EqualTo(35 - Math.Min(70, degreesASecond / 2)).Within(1e-9), "the other way too");
    }

    [Test]
    public void CSims_wheels_moved_up_to_six_degrees_a_step()
    {
        var sim = new GpsSimulationService();
        sim.Initialize(Start);
        var wheels = new List<double>();
        sim.GpsDataUpdated += (_, e) => wheels.Add(e.Data.SteerAngleDegrees);

        for (int i = 0; i < 16; i++) sim.Tick(35, Dt);

        // CSim.DoSimTick: 6 degrees a step while more than 11 away, 2 while more than 5, half a degree while more
        // than 1, then the angle asked. Each step, not only where they are after half a second: wheels that
        // jumped there, or went past and came back, got there too.
        Assert.That(wheels, Is.EqualTo(new[] { 6, 12, 18, 24, 26, 28, 30, 30.5, 31, 31.5, 32, 32.5, 33, 33.5, 34, 35 })
            .Within(1e-9));
    }

    [TestCase(0.0, 0.87, 0.75)]           // the Maxxum's antenna, facing north
    [TestCase(Math.PI / 2, 0.87, 0.75)]   // facing east
    [TestCase(2.3, 1.2, -0.4)]            // left of the middle
    [TestCase(4.0, -0.5, 0.0)]            // behind the rear axle
    public void The_fix_sent_is_where_the_antenna_is_and_the_GPS_cycle_takes_it_back_to_the_rear_axle(
        double heading, double ahead, double right)
    {
        var config = Tractor(2.7, 23, antennaAhead: ahead, antennaRight: right);
        var sim = new GpsSimulationService(config);
        sim.Initialize(Start);
        sim.SetHeading(heading);
        Wgs84 fix = Start;
        double fixHeading = double.NaN;
        sim.GpsDataUpdated += (_, e) => { fix = e.Data.Position; fixHeading = e.Data.HeadingRadians; };

        sim.Tick(0, Dt); // standing: the fix of a tractor at the start

        // The simulator moves on a sphere and the field's plane is the ellipsoid's: up to 3 mm a metre apart.
        var plane = new LocalPlane(Start, new SharedFieldProperties());
        var a = plane.ConvertWgs84ToGeoCoord(fix);
        var p = plane.ConvertWgs84ToGeoCoord(sim.CurrentPosition);
        double alongE = Math.Sin(heading), alongN = Math.Cos(heading);
        double rightE = Math.Cos(heading), rightN = -Math.Sin(heading);
        double dE = a.Easting - p.Easting, dN = a.Northing - p.Northing;
        Assert.That(dE * alongE + dN * alongN, Is.EqualTo(ahead).Within(0.005), "ahead of the rear axle");
        Assert.That(dE * rightE + dN * rightN, Is.EqualTo(right).Within(0.005), "right of the middle");

        double e = a.Easting, n = a.Northing;
        AntennaToPivotTransform.Apply(ref e, ref n, fixHeading, config.Vehicle, imuRollDegrees: 0);
        Assert.That(e, Is.EqualTo(p.Easting).Within(0.005));
        Assert.That(n, Is.EqualTo(p.Northing).Within(0.005), "the cycle's pivot is the simulated rear axle");
    }

    [Test]
    public void In_a_turn_the_antenna_ahead_of_the_axle_runs_on_a_wider_circle()
    {
        var (pivot, fix) = Circle(new GpsSimulationService(Tractor(2.7, 23, antennaAhead: 0.87)), 23);

        Assert.That(fix, Is.EqualTo(Math.Sqrt(pivot * pivot + 0.87 * 0.87)).Within(0.02));
    }

    [Test]
    public void A_wheelbase_that_is_no_length_turns_as_CSims()
    {
        Assert.That(GpsSimulationService.Wheelbase(0), Is.EqualTo(GpsSimulationService.CsimWheelbase));
        Assert.That(GpsSimulationService.Wheelbase(double.NaN), Is.EqualTo(GpsSimulationService.CsimWheelbase));
        Assert.That(GpsSimulationService.Wheelbase(-1), Is.EqualTo(GpsSimulationService.CsimWheelbase));
        Assert.That(GpsSimulationService.Wheelbase(2.7), Is.EqualTo(2.7));
    }

    // Sourcery on fork #573: the turn of a step is the step over the wheelbase, so a profile file with a wheelbase
    // of next to nothing turned the tractor thousands of times round in one step, and the heading was brought
    // back into range one turn at a time.
    [Test]
    public void A_wheelbase_outside_the_settings_range_is_held_to_it()
    {
        Assert.That(GpsSimulationService.Wheelbase(1e-9), Is.EqualTo(0.5));
        Assert.That(GpsSimulationService.Wheelbase(0.2), Is.EqualTo(0.5));
        Assert.That(GpsSimulationService.Wheelbase(0.5), Is.EqualTo(0.5));
        Assert.That(GpsSimulationService.Wheelbase(20), Is.EqualTo(20));
        Assert.That(GpsSimulationService.Wheelbase(1e9), Is.EqualTo(20));
    }

    // A profile file's wheelbase of next to nothing is refused by the store since official #1099 (the wheelbase
    // before it kept), so the simulator never gets one from the store; the shortest tractor still turns a few
    // degrees a step.
    [Test]
    public void The_shortest_tractor_turns_a_few_degrees_a_step()
    {
        var sim = new GpsSimulationService(Tractor(0.5, 30, wheelSpeed: 90));
        sim.Initialize(Start);
        sim.StepDistance = 5.0 / 40.0;
        for (int i = 0; i < 60; i++) sim.Tick(30, Dt);
        double before = sim.HeadingRadians;
        sim.Tick(30, Dt);
        double turn = Math.IEEERemainder(sim.HeadingRadians - before, 2 * Math.PI);
        Assert.That(turn, Is.GreaterThan(0).And.LessThan(0.1), "a few degrees a step, not turns");
    }

    [TestCase(0.0, 0.0)]
    [TestCase(1.0, 1.0)]
    [TestCase(7.0, 7.0 - 2 * Math.PI)]
    [TestCase(-1.0, 2 * Math.PI - 1.0)]
    [TestCase(-1e-20, 0.0)]                      // a hair under north is north, not a whole turn
    [TestCase(double.NaN, 0.0)]
    [TestCase(double.PositiveInfinity, 0.0)]
    [TestCase(double.NegativeInfinity, 0.0)]
    public void A_heading_is_brought_into_one_turn(double radians, double expected)
    {
        Assert.That(GpsSimulationService.NormalizeHeading(radians), Is.EqualTo(expected).Within(1e-12));
    }

    [TestCase(1e300)]
    [TestCase(-1e300)]
    [TestCase(1e17)]
    public void A_heading_far_out_of_range_is_brought_into_one_turn_at_once(double radians)
    {
        double heading = GpsSimulationService.NormalizeHeading(radians);

        Assert.That(heading, Is.GreaterThanOrEqualTo(0).And.LessThan(2 * Math.PI));
    }

    [Test]
    public void A_heading_set_far_out_of_range_is_brought_into_one_turn()
    {
        var sim = new GpsSimulationService(Tractor(2.7, 23));
        sim.Initialize(Start);

        sim.SetHeading(1e12 * 2 * Math.PI + 1.0);

        Assert.That(sim.HeadingRadians, Is.GreaterThanOrEqualTo(0).And.LessThan(2 * Math.PI));
    }

    [TestCase(double.NaN)]
    [TestCase(double.NegativeInfinity)]
    public void A_heading_set_that_is_no_number_is_not_taken(double radians)
    {
        var sim = new GpsSimulationService(Tractor(2.7, 23));
        sim.Initialize(Start);
        sim.SetHeading(1.25);

        sim.SetHeading(radians);

        Assert.That(sim.HeadingRadians, Is.EqualTo(1.25));
    }

    // On its own: as it was, this one never came back (2π taken off an infinite heading for ever).
    [Test]
    public void An_infinite_heading_set_is_not_taken()
    {
        var sim = new GpsSimulationService(Tractor(2.7, 23));
        sim.Initialize(Start);
        sim.SetHeading(1.25);

        sim.SetHeading(double.PositiveInfinity);

        Assert.That(sim.HeadingRadians, Is.EqualTo(1.25));
    }

    // Sourcery on fork #573: a step's time that is no number, or runs backwards, is no time passed. The wheels
    // took it so already and the tractor's place did not: one such step left a position that is no number, and
    // every fix after it.
    [TestCase(double.NaN, true)]
    [TestCase(double.NaN, false)]
    [TestCase(-0.5, true)]
    [TestCase(-0.5, false)]
    [TestCase(double.NegativeInfinity, true)]
    [TestCase(double.NegativeInfinity, false)]
    public void A_steps_time_that_is_no_time_moves_nothing_and_still_sends_the_fix(double dt, bool profile)
    {
        var sim = profile ? new GpsSimulationService(Tractor(2.7, 30, wheelSpeed: 20)) : new GpsSimulationService();
        Drive(sim);
        var (place, heading, wheels) = (sim.CurrentPosition, sim.HeadingRadians, sim.SteerAngleAverage);
        Wgs84? fix = null;
        double fixHeading = double.NaN;
        sim.GpsDataUpdated += (_, e) => { fix = e.Data.Position; fixHeading = e.Data.HeadingRadians; };

        sim.Tick(20, dt);

        Assert.That(sim.CurrentPosition.Latitude, Is.EqualTo(place.Latitude).Within(1e-12));
        Assert.That(sim.CurrentPosition.Longitude, Is.EqualTo(place.Longitude).Within(1e-12));
        Assert.That(sim.HeadingRadians, Is.EqualTo(heading));
        if (profile) Assert.That(sim.SteerAngleAverage, Is.EqualTo(wheels), "the wheels have had no time to turn");
        Assert.That(fix, Is.Not.Null, "the fix of a tractor standing is still sent");
        Assert.That(double.IsFinite(fix!.Value.Latitude) && double.IsFinite(fix.Value.Longitude)
            && double.IsFinite(fixHeading), "a fix with a place and a heading");

        sim.Tick(20, Dt); // and the next step drives on from there
        Assert.That(double.IsFinite(sim.CurrentPosition.Latitude) && double.IsFinite(sim.HeadingRadians));
        Assert.That(sim.CurrentPosition.Latitude, Is.Not.EqualTo(place.Latitude));
    }

    // On its own: as it was, this one never came back (an infinite turn brought into range one turn at a time).
    [TestCase(true)]
    [TestCase(false)]
    public void A_steps_time_without_end_moves_nothing(bool profile)
    {
        var sim = profile ? new GpsSimulationService(Tractor(2.7, 30, wheelSpeed: 20)) : new GpsSimulationService();
        Drive(sim);
        var (place, heading) = (sim.CurrentPosition, sim.HeadingRadians);

        sim.Tick(20, double.PositiveInfinity);

        Assert.That(sim.CurrentPosition.Latitude, Is.EqualTo(place.Latitude).Within(1e-12));
        Assert.That(sim.CurrentPosition.Longitude, Is.EqualTo(place.Longitude).Within(1e-12));
        Assert.That(sim.HeadingRadians, Is.EqualTo(heading));
    }

    // A second at 6 km/h with the wheels turned: the tractor is somewhere, facing some way, its wheels on the move.
    private static void Drive(GpsSimulationService sim)
    {
        sim.Initialize(Start);
        sim.StepDistance = 6.0 / 40.0;
        for (int i = 0; i < 30; i++) sim.Tick(10, Dt);
    }

    [Test]
    public void A_speed_that_is_no_number_moves_nothing()
    {
        var sim = new GpsSimulationService(Tractor(2.7, 30, wheelSpeed: 20));
        Drive(sim);
        var (place, heading) = (sim.CurrentPosition, sim.HeadingRadians);
        sim.StepDistance = double.NaN;

        sim.Tick(10, Dt);

        Assert.That(sim.CurrentPosition.Latitude, Is.EqualTo(place.Latitude).Within(1e-12));
        Assert.That(sim.CurrentPosition.Longitude, Is.EqualTo(place.Longitude).Within(1e-12));
        Assert.That(sim.HeadingRadians, Is.EqualTo(heading));
    }

    [Test]
    public void A_wheelbase_changed_while_the_simulator_runs_is_turned_on_from_the_next_step()
    {
        var config = Tractor(2.7, 30, wheelSpeed: 90);
        var sim = new GpsSimulationService(config);
        sim.Initialize(Start);
        sim.StepDistance = 5.0 / 40.0;
        for (int i = 0; i < 60; i++) sim.Tick(30, Dt);

        double before = sim.HeadingRadians;
        sim.Tick(30, Dt);
        double atLong = Math.IEEERemainder(sim.HeadingRadians - before, 2 * Math.PI);
        config.Vehicle.Wheelbase = 1.35; // another tractor's profile
        before = sim.HeadingRadians;
        sim.Tick(30, Dt);
        double atShort = Math.IEEERemainder(sim.HeadingRadians - before, 2 * Math.PI);

        Assert.That(atShort, Is.EqualTo(2 * atLong).Within(1e-9), "half the wheelbase, twice the turn");
    }
}
