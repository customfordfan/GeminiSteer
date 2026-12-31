// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Simulation;

namespace AgOpenWeb.Services.Tests.Simulation;

/// <summary>
/// The sim bar's "Add realistic roll, pitch and side draft" (phase 7b of the plan for steering a passive implement;
/// T, 8 Dec 2026: one tick box, nothing to set, "no major side hills, no major slip, just some average side hills and
/// slip"). The simulator drives phase 5b's second world on an ordinary field: these tests hold what it sends to an
/// ordinary field's range, and hold it to the profiles' machine and to the app's own reading of a fix.
/// </summary>
[TestFixture]
public class RealisticSimulatorTests
{
    private static readonly Wgs84 Start = new(41.0203, -95.4497);
    private const double Dt = 1.0 / 30.0;

    private static ConfigurationStore Machine(bool trailed = true)
    {
        var c = new ConfigurationStore();
        c.Vehicle.Wheelbase = 2.9;
        c.Vehicle.TrackWidth = 1.9;
        c.Vehicle.AntennaPivot = 1.2;
        c.Vehicle.AntennaHeight = 3.2;
        c.Vehicle.MaxSteerAngle = 35;
        c.Vehicle.HitchLength = 1.5;
        c.AutoSteer.WheelSpeedDegS = 25;
        c.Tool.IsToolTrailing = trailed;
        c.Tool.IsToolTBT = false;
        c.Tool.IsToolRearFixed = !trailed;
        c.Tool.IsToolFrontFixed = false;
        c.Tool.Width = 9;
        c.Tool.TrailingHitchLength = 5;
        c.Tool.WorkingPointFromHitch = 1.2;
        c.Connections.ImplementGpsAntennaHeight = 2;
        return c;
    }

    private sealed record Drive(List<SimulatedGpsData> Fixes, List<string> Implement, List<double> RearSlipDeg,
        List<double> ImplementSlipDeg, GpsSimulationService Sim);

    /// <summary><paramref name="seconds"/> at <paramref name="kmh"/>, heading <paramref name="headingDeg"/>, the
    /// steering held to the heading it started on (a simple steering, as the operator's hands).</summary>
    private static Drive DriveOn(ConfigurationStore c, double headingDeg, double seconds, double kmh = 9, Wgs84? from = null)
    {
        var sim = new GpsSimulationService(c) { IsRealistic = true };
        sim.Initialize(from ?? Start);
        sim.SetHeading(headingDeg * Math.PI / 180);
        sim.StepDistance = kmh / 40.0;
        var fixes = new List<SimulatedGpsData>();
        var implement = new List<string>();
        var rear = new List<double>();
        var body = new List<double>();
        sim.GpsDataUpdated += (_, e) => fixes.Add(e.Data);
        sim.ImplementSentence += (s, _) => implement.Add(s);
        double want = headingDeg * Math.PI / 180;
        for (int i = 0; i < seconds / Dt; i++)
        {
            double off = Math.IEEERemainder(sim.HeadingRadians - want, 2 * Math.PI);
            sim.Tick(Math.Clamp(-off * 180 / Math.PI * 2, -20, 20), Dt);
            var rig = sim.Realistic!.Rig!;
            if (i > 300)
            {
                rear.Add(rig.RearSlip * 180 / Math.PI);
                if (rig.TrailedBodies > 0) body.Add(rig.BodySlip(0) * 180 / Math.PI);
            }
        }
        return new Drive(fixes, implement, rear, body, sim);
    }

    private static double P95(IEnumerable<double> values)
    {
        var a = values.Select(Math.Abs).OrderBy(v => v).ToArray();
        return a[(int)(0.95 * (a.Length - 1))];
    }

    // The steering for the implement reads the tractor's turn from its IMU's yaw rate and its wheel angle sensor; the
    // simulator gave it a yaw rate of 0 and no wheels, and every bend was a straight to it (T, 10 Dec 2026).
    [TestCase(true)]
    [TestCase(false)]
    public void Each_fix_says_how_fast_the_tractor_turns_and_where_its_wheels_are(bool realistic)
    {
        var c = Machine();
        var sim = new GpsSimulationService(c) { IsRealistic = realistic };
        sim.Initialize(Start);
        sim.StepDistance = 9 / 40.0;
        var fixes = new List<SimulatedGpsData>();
        sim.GpsDataUpdated += (_, e) => fixes.Add(e.Data);
        for (int i = 0; i < 600; i++) sim.Tick(-6, Dt);   // wheels 6° left: a steady turn left
        var settled = fixes.Skip(300).ToList();
        // the turn the yaw rate says against the heading's own change, fix to fix
        double said = settled.Average(f => f.YawRateDegS);
        double turned = 0;
        for (int i = 1; i < settled.Count; i++)
            turned += Math.IEEERemainder(settled[i].HeadingDegrees - settled[i - 1].HeadingDegrees, 360);
        double measured = turned / ((settled.Count - 1) * Dt);
        Assert.Multiple(() =>
        {
            Assert.That(said, Is.LessThan(-3), "turning left at 2.5 m/s on 6° of lock: several degrees a second");
            Assert.That(said, Is.EqualTo(measured).Within(Math.Abs(measured) * 0.02), "the heading turns as fast as the yaw rate says");
            Assert.That(settled.Average(f => f.SteerAngleDegrees), Is.EqualTo(-6).Within(0.2), "the wheels where they were asked");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void The_implements_fix_carries_the_time_of_the_tractors_fix_of_the_same_step(bool realistic)
    {
        var c = Machine();
        c.Connections.ImplementGpsEnabled = true;
        var sim = new GpsSimulationService(c) { IsRealistic = realistic };
        sim.Initialize(Start);
        sim.StepDistance = 0.25;
        int tractorCs = -1;
        var times = new List<int>();
        sim.GpsDataUpdated += (_, e) => tractorCs = e.Data.TimeCentiseconds;
        sim.ImplementSentence += (_, cs) => { Assert.That(cs, Is.EqualTo(tractorCs)); times.Add(cs); };
        for (int i = 0; i < 300; i++) sim.Tick(0, Dt);   // 300 steps
        Assert.That(times, Has.Count.GreaterThan(20));
        Assert.That(times, Is.Ordered.Ascending.And.Unique);
        Assert.That(tractorCs, Is.EqualTo(300 * Dt * 100).Within(1), "the time driven");
    }

    // At 0 behind the hitch (not measured) the antenna stood on the pin: no heading, so the app had no place for it.
    [Test]
    public void An_implement_antenna_not_measured_is_simulated_at_the_implements_axle()
    {
        var c = Machine();
        c.Connections.ImplementGpsEnabled = true;
        c.Connections.ImplementGpsAntennaBehindHitch = 0;
        c.Connections.ImplementGpsAntennaRight = 0;
        var sim = new SimulatedImplementGps(c);
        sim.Step(Start, 0, 2, 0, Dt, 100);   // facing north, the implement straight behind
        var pivot = sim.Plane!.ConvertWgs84ToGeoCoord(Start);
        double toAxle = Math.Abs(c.Vehicle.HitchLength) + Math.Abs(c.Tool.TrailingHitchLength);
        Assert.That(toAxle - Math.Abs(c.Vehicle.HitchLength), Is.GreaterThan(1), "a drawbar worth the name");
        Assert.That(sim.Antenna.N, Is.EqualTo(pivot.Northing - toAxle).Within(0.01));
        Assert.That(sim.Antenna.E, Is.EqualTo(pivot.Easting).Within(0.01));
    }

    // At 10x two of three steps are no fix of the tractor's: a sentence of one of those had no tractor fix of its instant.
    [TestCase(false)]
    [TestCase(true)]
    public void In_the_time_lapse_every_implement_sentence_is_of_a_tractors_fix(bool realistic)
    {
        var c = Machine();
        c.Connections.ImplementGpsEnabled = true;
        var sim = new GpsSimulationService(c) { IsRealistic = realistic };
        sim.Initialize(Start);
        sim.StepDistance = 0.2;
        var lapse = new SimulatorTimeLapse(sim);
        var fixes = new System.Collections.Generic.HashSet<int>();
        var implement = new System.Collections.Generic.List<int>();
        sim.GpsDataUpdated += (_, e) => { if (!lapse.IsStepBetweenFixes) fixes.Add(e.Data.TimeCentiseconds); };
        sim.ImplementSentence += (_, t) => implement.Add(t);
        sim.Tick(0, Dt);   // at 1x before it: the implement's turn to send is out of step with the time-lapse's fixes
        fixes.Clear(); implement.Clear();
        lapse.Start(0);
        for (int i = 1; i <= 100; i++) lapse.Advance(i * 1000, 10_000, () => 0, () => true);
        Assert.That(implement, Has.Count.GreaterThan(90));
        Assert.That(implement.Where(t => !fixes.Contains(t)), Is.Empty);
        Assert.That(sim.IsBetweenFixes, Is.False);
    }

    [Test]
    public void Unticked_the_simulator_never_rolls_or_pitches()
    {
        var c = Machine();
        var sim = new GpsSimulationService(c);
        sim.Initialize(Start);
        sim.StepDistance = 0.25;
        var fixes = new List<SimulatedGpsData>();
        sim.GpsDataUpdated += (_, e) => fixes.Add(e.Data);
        string? heard = null;
        sim.ImplementSentence += (s, _) => heard = s;
        for (int i = 0; i < 300; i++) sim.Tick(0, Dt);
        Assert.That(fixes.All(f => f.RollDegrees == 0 && f.PitchDegrees == 0), Is.True);
        Assert.That(heard, Is.Null, "no implement receiver without the tick box");
        Assert.That(sim.Realistic, Is.Null, "nothing of it is made");
    }

    [Test]
    public void A_simulator_without_profiles_stays_CSim_s()
    {
        var sim = new GpsSimulationService { IsRealistic = true };
        Assert.That(sim.IsRealistic, Is.False);
    }

    [Test]
    public void Roll_and_pitch_are_an_ordinary_field_s_no_steep_side_hill()
    {
        var rolls = new List<double>();
        var pitches = new List<double>();
        foreach (double h in new[] { 0.0, 45, 90, 135 })
        {
            var d = DriveOn(Machine(), h, 240);
            rolls.AddRange(d.Fixes.Select(f => f.RollDegrees));
            pitches.AddRange(d.Fixes.Select(f => f.PitchDegrees));
        }
        double rollP95 = P95(rolls), pitchP95 = P95(pitches);
        double rollMax = rolls.Max(Math.Abs), pitchMax = pitches.Max(Math.Abs);
        TestContext.Out.WriteLine($"roll p95 {rollP95:F2} max {rollMax:F2}; pitch p95 {pitchP95:F2} max {pitchMax:F2}");
        Assert.Multiple(() =>
        {
            // average side hills: the tractor rolls a degree or more, now and then a few, never a steep side hill
            Assert.That(rollP95, Is.InRange(1.0, 4.5));
            Assert.That(rollMax, Is.LessThan(6.5));
            Assert.That(pitchP95, Is.InRange(1.0, 4.5));
            Assert.That(pitchMax, Is.LessThan(6.5));
        });
    }

    [Test]
    public void The_tyres_and_the_implement_slip_a_little_never_much()
    {
        var rear = new List<double>();
        var body = new List<double>();
        foreach (double h in new[] { 0.0, 90 })
        {
            var d = DriveOn(Machine(), h, 240);
            rear.AddRange(d.RearSlipDeg);
            body.AddRange(d.ImplementSlipDeg);
        }
        double rearP95 = P95(rear), bodyP95 = P95(body);
        TestContext.Out.WriteLine($"rear slip p95 {rearP95:F3} deg max {rear.Max(Math.Abs):F3}; implement slip p95 {bodyP95:F3} max {body.Max(Math.Abs):F3}");
        Assert.Multiple(() =>
        {
            Assert.That(rearP95, Is.InRange(0.03, 1.5));
            Assert.That(bodyP95, Is.InRange(0.05, 2.5));
        });
    }

    [Test]
    public void The_fix_leans_with_the_roll_as_the_app_takes_it_back()
    {
        var c = Machine();
        var d = DriveOn(c, 70, 120);
        var rig = d.Sim.Realistic!.Rig!;
        var plane = d.Sim.Realistic.Plane!;
        var f = d.Fixes[^1];
        var p = plane.ConvertWgs84ToGeoCoord(f.Position);
        double e = p.Easting, n = p.Northing;
        AntennaToPivotTransform.Apply(ref e, ref n, f.HeadingRadians, c.Vehicle, f.RollDegrees);
        double h = rig.Heading;
        double across = (e - rig.E) * Math.Cos(h) - (n - rig.N) * Math.Sin(h);
        TestContext.Out.WriteLine($"roll {f.RollDegrees:F2}, pitch {f.PitchDegrees:F2}, across {across * 100:F2} cm");
        // the app takes the roll's lean back across the tractor; the pitch's lean along it is the app's to ignore
        Assert.That(Math.Abs(across), Is.LessThan(0.02));
        Assert.That(Math.Abs(f.RollDegrees), Is.GreaterThan(0.05), "the test is worth nothing on level ground");
    }

    [Test]
    public void The_same_place_has_the_same_ground_another_place_another()
    {
        var a = DriveOn(Machine(), 30, 20);
        var b = DriveOn(Machine(), 30, 20);
        var far = DriveOn(Machine(), 30, 20, from: new Wgs84(41.05, -95.40));
        Assert.That(b.Fixes.Select(x => x.RollDegrees), Is.EqualTo(a.Fixes.Select(x => x.RollDegrees)));
        Assert.That(far.Sim.Realistic!.Ground!.Seed, Is.Not.EqualTo(a.Sim.Realistic!.Ground!.Seed));
    }

    [Test]
    public void The_physics_runs_the_same_whatever_the_ticks_are()
    {
        var c = Machine();
        var one = new GpsSimulationService(c) { IsRealistic = true };
        var three = new GpsSimulationService(c) { IsRealistic = true };
        foreach (var s in new[] { one, three }) { s.Initialize(Start); s.StepDistance = 0.25; }
        for (int i = 0; i < 100; i++)
        {
            one.Tick(3, 0.1);
            for (int k = 0; k < 3; k++) three.Tick(3, 0.1 / 3);
        }
        var plane = new LocalPlane(Start, new SharedFieldProperties());
        var p1 = plane.ConvertWgs84ToGeoCoord(one.CurrentPosition);
        var p3 = plane.ConvertWgs84ToGeoCoord(three.CurrentPosition);
        double gap = Math.Sqrt(Math.Pow(p1.Easting - p3.Easting, 2) + Math.Pow(p1.Northing - p3.Northing, 2));
        Assert.That(gap, Is.LessThan(0.01), "the time-lapse's 1/30 s steps and the real time's drive the same tractor");
    }

    [Test]
    public void A_trailed_implement_sends_its_board_s_sentence_ten_times_a_second()
    {
        var d = DriveOn(Machine(), 0, 10);
        Assert.That(d.Implement.Count, Is.InRange(98, 101));
        Assert.That(ImplementGpsSentence.TryParse(System.Text.Encoding.ASCII.GetBytes(d.Implement[^1]), out var fix), Is.True);
        var plane = d.Sim.Realistic!.Plane!;
        var x = d.Sim.Realistic.Rig!.ImplementAntenna!.Value;
        var at = plane.ConvertWgs84ToGeoCoord(new Wgs84(fix.Latitude, fix.Longitude));
        Assert.Multiple(() =>
        {
            Assert.That(at.Easting, Is.EqualTo(x.E).Within(0.01));
            Assert.That(at.Northing, Is.EqualTo(x.N).Within(0.01));
            Assert.That(fix.TimeCentiseconds, Is.EqualTo(-1), "no time: the app pairs it with the tractor's latest fix");
            Assert.That(fix.WorkInput, Is.EqualTo(ImplementWorkInput.Closed));
            // a board with an IMU: the app reads a PANDA's roll only with an IMU heading, and with 65535 there the
            // simulator's roll was dropped (the steering borrowed the tractor's, the gauge had no implement bar)
            Assert.That(fix.Roll, Is.EqualTo(x.Roll).Within(0.06), "the implement's own roll is read");
            double hdg = x.Heading * 180 / Math.PI;
            Assert.That(Math.Abs(((fix.Heading - hdg) % 360 + 540) % 360 - 180), Is.LessThan(0.06), "its IMU heading");
        });
    }

    [Test]
    public void A_mounted_implement_has_no_receiver_but_still_holds_the_tractor()
    {
        var d = DriveOn(Machine(trailed: false), 90, 20);
        Assert.That(d.Implement, Is.Empty);
        Assert.That(d.Sim.Realistic!.Rig!.Implement.Linkage, Is.EqualTo(AgOpenWeb.SlideSimulator.Linkage.RearMounted));
    }

    [Test]
    public void Turned_round_or_moved_the_tractor_starts_from_there()
    {
        var c = Machine();
        var sim = new GpsSimulationService(c) { IsRealistic = true };
        sim.Initialize(Start);
        sim.StepDistance = 0.25;
        for (int i = 0; i < 60; i++) sim.Tick(0, Dt);
        double before = sim.HeadingRadians;
        sim.SetHeading(before + Math.PI);
        sim.Tick(0, Dt);
        Assert.That(Math.Abs(Math.IEEERemainder(sim.HeadingRadians - before - Math.PI, 2 * Math.PI)), Is.LessThan(0.01));
        var there = new Wgs84(41.03, -95.44);
        sim.Initialize(there);
        sim.Tick(0, Dt);
        var plane = new LocalPlane(there, new SharedFieldProperties());
        var p = plane.ConvertWgs84ToGeoCoord(sim.CurrentPosition);
        Assert.That(Math.Sqrt(p.Easting * p.Easting + p.Northing * p.Northing), Is.LessThan(0.1));
    }

    [Test]
    public void Unticked_again_the_simulator_goes_on_from_where_the_rig_left_it()
    {
        var c = Machine();
        var sim = new GpsSimulationService(c) { IsRealistic = true };
        sim.Initialize(Start);
        sim.StepDistance = 0.25;
        for (int i = 0; i < 90; i++) sim.Tick(0, Dt);
        var at = sim.CurrentPosition;
        sim.IsRealistic = false;
        var fixes = new List<SimulatedGpsData>();
        sim.GpsDataUpdated += (_, e) => fixes.Add(e.Data);
        sim.Tick(0, Dt);
        var plane = new LocalPlane(at, new SharedFieldProperties());
        var p = plane.ConvertWgs84ToGeoCoord(sim.CurrentPosition);
        Assert.That(Math.Sqrt(p.Easting * p.Easting + p.Northing * p.Northing), Is.LessThan(0.2));
        Assert.That(fixes[^1].RollDegrees, Is.EqualTo(0));
    }

    [TestCase(80.0)]
    [TestCase(100.0)]
    public void A_sharp_trailed_implement_never_pushes_or_steers_the_tractor(double maxAngleDeg)
    {
        var c80 = Machine(trailed: true);
        c80.Vehicle.Wheelbase = 3.05;
        c80.Vehicle.TrackWidth = 1.93;
        c80.Vehicle.HitchLength = 1.4;
        c80.Vehicle.MaxSteerAngle = 38;
        c80.Tool.Width = 12;
        c80.Tool.TrailingHitchLength = 7.0;
        c80.Tool.TrailingMaxAngle = 80;

        var cVar = Machine(trailed: true);
        cVar.Vehicle.Wheelbase = 3.05;
        cVar.Vehicle.TrackWidth = 1.93;
        cVar.Vehicle.HitchLength = 1.4;
        cVar.Vehicle.MaxSteerAngle = 38;
        cVar.Tool.Width = 12;
        cVar.Tool.TrailingHitchLength = 7.0;
        cVar.Tool.TrailingMaxAngle = maxAngleDeg;

        var simRef = new GpsSimulationService(c80) { IsRealistic = true };
        var simVar = new GpsSimulationService(cVar) { IsRealistic = true };
        foreach (var s in new[] { simRef, simVar })
        {
            s.Initialize(Start);
            s.StepDistance = 2.5 * GpsSimulationService.StepSeconds;
        }

        double maxYawDegS = 0, maxSlipDeg = 0;
        for (int i = 0; i < (int)(12.0 / Dt); i++)
        {
            simRef.Tick(38, Dt);
            simVar.Tick(38, Dt);
            var rig = simVar.Realistic!.Rig!;
            maxYawDegS = Math.Max(maxYawDegS, Math.Abs(rig.YawRate * 180 / Math.PI));
            maxSlipDeg = Math.Max(maxSlipDeg, Math.Abs(rig.RearSlip * 180 / Math.PI));
            Assert.That(double.IsFinite(rig.E) && double.IsFinite(rig.N) && double.IsFinite(rig.Heading), Is.True);
        }

        // Drive straight for 6 s from the sharp angle: implement must swing back out and tractor path must not depend on TrailingMaxAngle.
        for (int i = 0; i < (int)(6.0 / Dt); i++)
        {
            simRef.Tick(0, Dt);
            simVar.Tick(0, Dt);
            var rig = simVar.Realistic!.Rig!;
            maxYawDegS = Math.Max(maxYawDegS, Math.Abs(rig.YawRate * 180 / Math.PI));
            maxSlipDeg = Math.Max(maxSlipDeg, Math.Abs(rig.RearSlip * 180 / Math.PI));
        }

        var rigRef = simRef.Realistic!.Rig!;
        var rigVar = simVar.Realistic!.Rig!;
        double relDeg = Math.Abs(Math.IEEERemainder(rigVar.BodyHeading(0) - rigVar.Heading, 2 * Math.PI) * 180 / Math.PI);

        Assert.Multiple(() =>
        {
            Assert.That(maxYawDegS, Is.LessThan(60), "no violent tractor yaw spin at sharp hitch angle");
            Assert.That(maxSlipDeg, Is.LessThan(10), "no sideways tractor shove at sharp hitch angle");
            Assert.That(rigVar.E, Is.EqualTo(rigRef.E).Within(1e-9), "tractor easting independent of trailed max angle");
            Assert.That(rigVar.N, Is.EqualTo(rigRef.N).Within(1e-9), "tractor northing independent of trailed max angle");
            Assert.That(rigVar.Heading, Is.EqualTo(rigRef.Heading).Within(1e-9), "tractor heading independent of trailed max angle");
            Assert.That(relDeg, Is.LessThan(40), "implement swings smoothly back behind tractor on straight");
        });
    }

    [Test]
    public void On_flat_ground_a_sharp_angled_trailed_implement_settles_straight_with_zero_yaw()
    {
        var c = Machine(trailed: true);
        c.Vehicle.Wheelbase = 3.05;
        c.Vehicle.TrackWidth = 1.93;
        c.Vehicle.HitchLength = 1.4;
        c.Vehicle.MaxSteerAngle = 38;
        c.Tool.Width = 12;
        c.Tool.TrailingHitchLength = 7.0;
        c.Tool.TrailingMaxAngle = 100;

        var rig = new AgOpenWeb.SlideSimulator.DynamicRig(
            RealisticSimulation.Tractor(c),
            RealisticSimulation.Implement(c),
            AgOpenWeb.SlideSimulator.PlaneGround.Flat(),
            AgOpenWeb.SlideSimulator.DynamicWorld.Default with { GripWander = 0, SteerBacklashDeg = 0 });
        rig.Place(0, 0, 0, 2.5);
        for (int i = 0; i < (int)(12.0 / rig.StepSeconds); i++) rig.Step(38);
        double relAfterTurn = Math.Abs(AgOpenWeb.SlideSimulator.GuidePath.Wrap(rig.BodyHeading(0) - rig.Heading) * 180 / Math.PI);
        Assert.That(relAfterTurn, Is.GreaterThan(85), "turn must actually drive implement past 85 degrees");

        // Straighten wheels: wait 3.0 s for the steering actuator to unwind from 38° at 25°/s (+ delay/lag)
        // and tire relaxation to settle while the implement is still at a sharp angle, and verify the tractor holds dead straight.
        for (int i = 0; i < (int)(3.0 / rig.StepSeconds); i++) rig.Step(0);
        double relMidStraight = Math.Abs(AgOpenWeb.SlideSimulator.GuidePath.Wrap(rig.BodyHeading(0) - rig.Heading) * 180 / Math.PI);
        double yawAfterStraight = Math.Abs(rig.YawRate * 180 / Math.PI);
        double slipAfterStraight = Math.Abs(rig.RearSlip * 180 / Math.PI);
        Assert.Multiple(() =>
        {
            Assert.That(Math.Abs(rig.WheelDeg), Is.LessThan(0.01), "steering wheels must have returned to straight");
            Assert.That(relMidStraight, Is.GreaterThan(25), "implement must still be sharply angled during straight check");
            Assert.That(yawAfterStraight, Is.LessThan(0.05), "angled implement must not steer tractor with wheels straight");
            Assert.That(slipAfterStraight, Is.LessThan(0.05), "angled implement must not push tractor sideways with wheels straight");
        });

        for (int i = 0; i < (int)(3.0 / rig.StepSeconds); i++) rig.Step(0);
        double relAfterStraight = Math.Abs(AgOpenWeb.SlideSimulator.GuidePath.Wrap(rig.BodyHeading(0) - rig.Heading) * 180 / Math.PI);
        Assert.That(relAfterStraight, Is.LessThan(40), "implement must swing cleanly back out from > 90 degrees");
    }

    [TestCase(80.0)]
    [TestCase(100.0)]
    public void A_tbt_rig_stays_stable_and_never_steers_the_tractor_in_a_sharp_turn(double maxAngleDeg)
    {
        ConfigurationStore Tbt(double maxAngle)
        {
            var c = Machine(trailed: false);
            c.Vehicle.Wheelbase = 3.05;
            c.Vehicle.TrackWidth = 1.93;
            c.Vehicle.HitchLength = 1.4;
            c.Vehicle.MaxSteerAngle = 38;
            c.Tool.IsToolTrailing = false;
            c.Tool.IsToolTBT = true;
            c.Tool.IsToolRearFixed = false;
            c.Tool.Width = 18;
            c.Tool.TankTrailingHitchLength = 4.5;
            c.Tool.TrailingHitchLength = 7.0;
            c.Tool.TrailingMaxAngle = maxAngle;
            return c;
        }

        var simRef = new GpsSimulationService(Tbt(80)) { IsRealistic = true };
        var simVar = new GpsSimulationService(Tbt(maxAngleDeg)) { IsRealistic = true };
        foreach (var s in new[] { simRef, simVar })
        {
            s.Initialize(Start);
            s.StepDistance = 2.5 * GpsSimulationService.StepSeconds;
        }

        double maxYawDegS = 0, maxSlipDeg = 0;
        for (int i = 0; i < (int)(12.0 / Dt); i++)
        {
            simRef.Tick(35, Dt);
            simVar.Tick(35, Dt);
            var rig = simVar.Realistic!.Rig!;
            maxYawDegS = Math.Max(maxYawDegS, Math.Abs(rig.YawRate * 180 / Math.PI));
            maxSlipDeg = Math.Max(maxSlipDeg, Math.Abs(rig.RearSlip * 180 / Math.PI));
            Assert.That(double.IsFinite(rig.E) && double.IsFinite(rig.N) && double.IsFinite(rig.Heading), Is.True);
        }

        for (int i = 0; i < (int)(4.0 / Dt); i++)
        {
            simRef.Tick(0, Dt);
            simVar.Tick(0, Dt);
            var rig = simVar.Realistic!.Rig!;
            maxYawDegS = Math.Max(maxYawDegS, Math.Abs(rig.YawRate * 180 / Math.PI));
            maxSlipDeg = Math.Max(maxSlipDeg, Math.Abs(rig.RearSlip * 180 / Math.PI));
        }

        var rigRef = simRef.Realistic!.Rig!;
        var rigVar = simVar.Realistic!.Rig!;
        Assert.Multiple(() =>
        {
            Assert.That(maxYawDegS, Is.LessThan(60), "no TBT yaw spin blowup at sharp hitch angle");
            Assert.That(maxSlipDeg, Is.LessThan(10), "no TBT sideways tractor shove at sharp hitch angle");
            Assert.That(rigVar.E, Is.EqualTo(rigRef.E).Within(1e-9), "tractor easting independent of TBT max angle");
            Assert.That(rigVar.N, Is.EqualTo(rigRef.N).Within(1e-9), "tractor northing independent of TBT max angle");
            Assert.That(rigVar.Heading, Is.EqualTo(rigRef.Heading).Within(1e-9), "tractor heading independent of TBT max angle");
        });
    }
}
