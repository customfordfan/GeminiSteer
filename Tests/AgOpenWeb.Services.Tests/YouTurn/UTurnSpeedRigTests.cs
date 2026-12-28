// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The warning to slow down before a U-turn driven on the closed-loop obstacle rig (<see cref="ObstacleScenarioRig"/>:
/// the real GPS cycle steering a bicycle model whose wheels turn at a set speed, answering late) to the automatic U-turn
/// at the north end of a 200 × 600 m field with a hard fence and a 20 m headland, an 8 m rear implement. What the rig
/// really did (how far the tractor went past the planned turn, how far off the next pass it handed the turn back) is
/// held against what the operator was told. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class UTurnSpeedRigTests
{
    internal static ObstacleTestField.Built Field()
    {
        var outer = ObstacleTestField.Polygon(new[] { (-100.0, -300.0), (100, -300), (100, 300), (-100, 300) });
        outer.IsHard = true;
        var boundary = new Boundary { OuterBoundary = outer };
        var headland = new PolygonOffsetService()
            .CreateInwardOffset(outer.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList(), ObstacleTestField.HeadlandWidth)!;
        boundary.HeadlandPolygon = ObstacleTestField.Polygon(headland.Select(p => (p.Easting, p.Northing)).ToArray());
        return new ObstacleTestField.Built
        {
            Boundary = boundary,
            HeadlandLine = headland.Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList(),
            Obstacles = Array.Empty<ObstacleTestField.Obstacle>(),
        };
    }

    /// <summary>What one run did.</summary>
    /// <param name="Wide">How far the pivot went north of the planned turn's furthest point, metres.</param>
    /// <param name="LandOff">How far the pivot was from the next pass when the turn was handed back, metres.</param>
    /// <param name="Fence">The pivot's least distance from the north fence, metres.</param>
    /// <param name="Planned">The turn as planned.</param>
    internal sealed record Run(double Wide, double LandOff, double Fence, List<(string Text, double E, double N)> Notices,
        List<Vec3>? Planned, bool Turned, List<string> Log);

    /// <summary>One run north on the pass through E 0 at <paramref name="kmh"/> to the U-turn at the north end and onto the next pass.</summary>
    internal static Run Drive(double kmh, double wheelDegS, double delayS, double wheelSetting, double radius = 6,
        double fromBoundary = 2, bool stanley = false, ForkExtra extrasOff = ForkExtra.None)
    {
        using var rig = new ObstacleScenarioRig(Field(), "rear", 8);
        var c = ConfigurationStore.Instance;
        c.Guidance.UTurnRadius = radius;
        c.Guidance.UTurnDistanceFromBoundary = fromBoundary;
        c.Guidance.IsPurePursuit = !stanley;
        c.Vehicle.MaxSteerAngle = ObstacleScenarioRig.MaxSteerDeg;
        c.AutoSteer.WheelSpeedDegS = wheelSetting;
        c.ForkExtras.Off = extrasOff; // the rig makes a new store: switched off here, after it
        rig.SteerRate = wheelDegS;
        rig.SteerDelay = delayS;
        rig.Speed = kmh / 3.6;
        rig.UseTrack(Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0)), 0);
        rig.Place(4, 200, 0); // on the pass: an 8 m implement's first pass is 4 m right of the line
        rig.Engage();

        List<Vec3>? planned = null;
        double maxN = double.MinValue, landOff = double.NaN;
        bool turned = false;
        for (int i = 0; i < 1200 && rig.Engaged; i++)
        {
            rig.Fix();
            if (!rig.Executing && rig.Last.YouTurn?.TurnPath is { Count: > 2 } p && !turned) planned = p.ToList();
            if (rig.Executing) turned = true;
            maxN = Math.Max(maxN, rig.N);
            if (turned && !rig.Executing && double.IsNaN(landOff) && planned != null)
            {
                // Handed back to the line: how far from the next pass (the planned turn's last stretch).
                var a = planned[^2];
                var b = planned[^1];
                double h = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing);
                landOff = Math.Abs((rig.E - b.Easting) * Math.Cos(h) - (rig.N - b.Northing) * Math.Sin(h));
            }
            if (turned && !rig.Executing && rig.N < 200) break;
        }
        double wide = planned == null ? double.NaN : maxN - planned.Max(p => p.Northing);
        return new Run(wide, landOff, 300 - maxN, rig.SpeedNotices, planned, turned, rig.Log);
    }

    private static int? SpeedTold(string text) =>
        text.StartsWith("Slow down to ", StringComparison.Ordinal) ? int.Parse(text.Substring(13, text.IndexOf(' ', 13) - 13)) : null;

    [Test]
    public void Slow_steering_too_fast_is_told_once_before_the_turn_with_a_speed_that_drives_it_well()
    {
        // Wheels at 12°/s, a 6 m radius: at 12 km/h the tractor goes 1.8 m past the turn, toward the fence.
        var fast = Drive(12, 12, 0.2, 12);
        Assert.That(fast.Turned, Is.True);
        Assert.That(fast.Notices, Has.Count.EqualTo(1), "told once at this end");
        var (text, _, n) = fast.Notices[0];
        Assert.That(text, Does.EndWith(" km/h for the U-turn"));
        int? told = SpeedTold(text);
        Assert.That(told, Is.Not.Null.And.InRange(7, 11), text);
        // Told seconds before the turn starts, in time to slow down.
        Assert.That(n, Is.LessThan(fast.Planned![0].Northing - 20), "told before the turn");
        Assert.That(fast.Wide, Is.GreaterThan(1.5), $"at 12 km/h the tractor went {fast.Wide:F2} m past the turn");

        // At the speed told the turn is driven well, and nothing is said.
        var slowed = Drive(told!.Value, 12, 0.2, 12);
        Assert.That(slowed.Notices, Is.Empty, $"not told at {told} km/h");
        Assert.That(slowed.Wide, Is.LessThan(UTurnSpeed.Room(2)), $"at {told} km/h {slowed.Wide:F2} m past the turn");
        Assert.That(slowed.LandOff, Is.LessThan(UTurnSpeed.LandTolerance));
    }

    [Test]
    public void Landing_off_the_next_pass_is_told()
    {
        // A 4.5 m radius with wheels at 12°/s: at 14 km/h the tractor hands the turn back 3 m off the next pass.
        var r = Drive(14, 12, 0.2, 12, radius: 4.5);
        Assert.That(r.LandOff, Is.GreaterThan(2), "the rig lands well off the next pass");
        Assert.That(r.Notices, Has.Count.EqualTo(1));
        Assert.That(SpeedTold(r.Notices[0].Text), Is.Not.Null.And.LessThan(14));
    }

    [Test]
    public void Quick_steering_or_a_slow_speed_is_not_told()
    {
        // The tester's tractors: wheels at 24-25°/s go no further than the turn at any speed AutoSteer steers at.
        foreach (double kmh in new[] { 8.0, 12, 14 })
            Assert.That(Drive(kmh, 25, 0.2, 25, fromBoundary: 0.5).Notices, Is.Empty, $"25°/s at {kmh} km/h");
        // Slow steering at the tester's working speed.
        Assert.That(Drive(8, 15, 0.2, 15).Notices, Is.Empty, "15°/s at 8 km/h");
    }

    [Test]
    public void A_wheel_speed_never_measured_is_taken_as_slow()
    {
        // Quick wheels, not measured: the model takes 15°/s, and at 12 km/h with 0.5 m from the fence that is too fast.
        var unmeasured = Drive(12, 25, 0.2, wheelSetting: 0, fromBoundary: 0.5);
        Assert.That(unmeasured.Notices, Has.Count.EqualTo(1), "not measured: told as for slow steering");
        Assert.That(Drive(12, 25, 0.2, wheelSetting: 25, fromBoundary: 0.5).Notices, Is.Empty, "measured 25°/s: not told");
    }

    [Test]
    public void Switched_off_on_the_Fork_Extras_page_nothing_is_told_and_the_turn_is_steered_the_same()
    {
        var on = Drive(12, 12, 0.2, 12);
        Assert.That(on.Notices, Has.Count.EqualTo(1), "on: told");
        var off = Drive(12, 12, 0.2, 12, extrasOff: ForkExtra.UTurnSlowDownWarning);
        Assert.That(off.Notices, Is.Empty, "off: as official, no warning");
        Assert.That((off.Wide, off.LandOff), Is.EqualTo((on.Wide, on.LandOff)), "the warning never steered");
    }

    /// <summary>The calibration table: what the rig did and what the model said, by speed, wheel speed and radius.</summary>
    [Test]
    [Explicit("calibration table, about a minute")]
    public void Table()
    {
        foreach (var (wheel, delay) in new[] { (25.0, 0.2), (15.0, 0.2), (12.0, 0.2), (15.0, 0.3) })
            foreach (double radius in new[] { 6.0, 4.5 })
                foreach (double from in new[] { 2.0, 0.5 })
                    foreach (double kmh in new[] { 6.0, 8, 10, 12, 14 })
                    {
                        var r = Drive(kmh, wheel, delay, wheel, radius, from);
                        string model = "";
                        if (r.Planned != null)
                        {
                            var c = ConfigurationStore.Instance;
                            var tractor = new UTurnSpeed.Tractor(ObstacleScenarioRig.Wheelbase, ObstacleScenarioRig.MaxSteerDeg, wheel,
                                false, c.Guidance.StanleyHeadingErrorGain, c.Guidance.StanleyDistanceErrorGain, c.Guidance.UTurnCompensation, c.Guidance.UTurnStyle,
                                UTurnSpeed.TractorOf(c).LookAhead);
                            var d = UTurnSpeed.Run(r.Planned, kmh, tractor,
                                (v, x) => AgOpenWeb.Services.Pipeline.GoalLookAheadDistance.For(c, v, x),
                                new YouTurnGuidanceService(), new Models.YouTurn.YouTurnGuidanceInput());
                            model = FormattableString.Invariant($"model wide {d.Wide,5:F2} land {d.LandOff,5:F2} off {d.OffPath,4:F1}{(d.Lost ? " LOST" : "")}");
                        }
                        TestContext.Out.WriteLine(FormattableString.Invariant(
                            $"{wheel,2:F0}°/s {delay:F1}s R{radius,3:F1} from {from:F1} {kmh,4:F0} km/h: rig wide {r.Wide,5:F2} land {r.LandOff,5:F2} fence {r.Fence,5:F2}{(r.Turned ? "" : " NO TURN")} | {model} | told: {string.Join("; ", r.Notices.Select(x => x.Text))}"));
                    }
    }
}
