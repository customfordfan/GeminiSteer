// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Tool;

namespace AgOpenWeb.Services.Tests.Tool;

/// <summary>
/// The tool's position holds a trailed implement at its largest angle to the tractor
/// (<see cref="ToolConfig.TrailingMaxAngle"/>), where its drawbar touches a rear tyre: on full lock a tester's drill
/// was drawn folded over the tractor (1 Dec 2026). With no limit set it is AgOpenGPS's, as before. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class TrailedMaxAngleToolPositionTests
{
    private const double Deg = Math.PI / 180;

    // The tester's drill: the pin 1.70 m behind the rear axle, the wheels 4.15 m behind the pin, the discs 1.6 m ahead
    // of the wheels. Full lock at 35° on a 2.7 m wheelbase: the rear axle on a 3.86 m circle.
    private static ConfigurationStore Rig(string mount, double maxDeg)
    {
        var c = new ConfigurationStore();
        ConfigurationStore.SetInstance(c);
        c.Vehicle.AntennaPivot = 0;
        c.Vehicle.HitchLength = 1.70;
        c.Tool.TrailingHitchLength = 4.15;
        c.Tool.TrailingToolToPivotLength = -1.6;
        c.Tool.TankTrailingHitchLength = 2.5;
        c.Tool.IsToolFrontFixed = c.Tool.IsToolRearFixed = false;
        c.Tool.IsToolTrailing = true;
        c.Tool.IsToolTBT = mount == "tbt";
        c.Tool.TrailingMaxAngle = maxDeg;
        return c;
    }

    /// <summary>60 m straight north (past the start-up snap), then round a circle to the right.</summary>
    private static IEnumerable<(Vec3 pivot, double heading)> Path(double radius)
    {
        const double step = 0.2;
        double n = 0;
        for (int i = 0; i < 300; i++) { n += step; yield return (new Vec3(0, n, 0), 0); }
        for (int i = 1; i <= 600; i++)
        {
            double a = i * step / radius;
            yield return (new Vec3(radius - radius * Math.Cos(a), n + radius * Math.Sin(a), a % (2 * Math.PI)), a % (2 * Math.PI));
        }
    }

    private static double Off(double a, double b) => Math.Abs(Math.IEEERemainder(a - b, 2 * Math.PI)) / Deg;

    /// <summary>The largest angle of the tool (a TBT tool's tank) to the tractor over the drive, degrees, and the
    /// tool's headings, step by step.</summary>
    private static (double worst, List<double> headings) Drive(string mount, double maxDeg, double radius)
    {
        var c = Rig(mount, maxDeg);
        var t = new ToolPositionService(c);
        double worst = 0; var headings = new List<double>();
        foreach (var (pivot, heading) in Path(radius))
        {
            t.Update(pivot, heading);
            double pulled = mount == "tbt" ? t.TankPosition.Heading : t.ToolHeading;
            worst = Math.Max(worst, Off(pulled, heading));
            headings.Add(t.ToolHeading);
            // The map places the implement from the hitch and the headings: still on the tool's position.
            var (me, mn) = RigGeometry.TrailedToolCentre(t.HitchPosition.Easting, t.HitchPosition.Northing,
                t.TankPosition.Heading, t.ToolHeading, c.Tool);
            Assert.That(Math.Abs(me - t.ToolPosition.Easting) + Math.Abs(mn - t.ToolPosition.Northing), Is.LessThan(1e-9));
        }
        return (worst, headings);
    }

    [Test]
    public void On_full_lock_the_drill_stops_at_the_tyre()
    {
        double r = 2.7 / Math.Tan(35 * Deg);
        var (free, _) = Drive("trailing", 0, r);
        var (held, _) = Drive("trailing", 75, r);
        Assert.Multiple(() =>
        {
            Assert.That(free, Is.GreaterThan(95), "without the setting it swings over the tractor, as before");
            Assert.That(held, Is.EqualTo(75).Within(0.01), "held where the drawbar touches the tyre");
        });
    }

    [Test]
    public void A_TBT_tank_stops_at_the_tyre()
    {
        var (held, _) = Drive("tbt", 60, 2.7 / Math.Tan(35 * Deg));
        Assert.That(held, Is.EqualTo(60).Within(0.01));
    }

    [TestCase("trailing", 75)]
    [TestCase("tbt", 60)]
    public void Under_its_largest_angle_the_implement_is_where_it_is_with_none(string mount, double maxDeg)
    {
        // Held only at the tyre: on the straight and in the turn until the free one passes the limit, the same place.
        double r = 2.7 / Math.Tan(35 * Deg);
        var (freeAngles, free) = Steps(mount, 0, r);
        var (heldAngles, held) = Steps(mount, maxDeg, r);
        int passes = freeAngles.FindIndex(a => a > maxDeg);
        Assert.That(passes, Is.GreaterThan(300), "the free one passes the limit in the turn, not on the straight");
        for (int i = 0; i < passes; i++)
        {
            Assert.That(held[i], Is.EqualTo(free[i]).Within(1e-12), $"step {i}");
            Assert.That(heldAngles[i], Is.EqualTo(freeAngles[i]).Within(1e-9), $"step {i}");
        }
        Assert.That(heldAngles[250], Is.LessThan(1e-6), "straight behind on the straight");
    }

    /// <summary>Step by step, the angle of the tool (a TBT tool's tank) to the tractor, degrees, and the tool's heading.</summary>
    private static (List<double> angles, List<double> headings) Steps(string mount, double maxDeg, double radius)
    {
        var t = new ToolPositionService(Rig(mount, maxDeg));
        var angles = new List<double>(); var headings = new List<double>();
        foreach (var (pivot, heading) in Path(radius))
        {
            t.Update(pivot, heading);
            angles.Add(Off(mount == "tbt" ? t.TankPosition.Heading : t.ToolHeading, heading));
            headings.Add(t.ToolHeading);
        }
        return (angles, headings);
    }

    [Test]
    public void In_a_U_turn_at_the_turn_radius_nothing_changes()
    {
        // At 6 m the drill settles near 57°: a limit of 75° never acts.
        var (_, free) = Drive("trailing", 0, 6.0);
        var (_, held) = Drive("trailing", 75, 6.0);
        Assert.That(held, Is.EqualTo(free));
    }

    [Test]
    public void The_U_turn_model_follows_the_tool_position()
    {
        // ImplementSweptPath is what the U-turn's checks and the paths drawn for the implement follow it with: on full
        // lock, held, it must put the tool where the tool position does.
        double r = 2.7 / Math.Tan(35 * Deg);
        var c = Rig("trailing", 75);
        var t = new ToolPositionService(c);
        var path = Path(r).Select(p => p.pivot).ToList();
        var live = new List<double>();
        for (int i = 0; i < path.Count - 1; i++)
        {
            // The model's heading at a point: towards the next one.
            double h = Math.Atan2(path[i + 1].Easting - path[i].Easting, path[i + 1].Northing - path[i].Northing);
            if (h < 0) h += 2 * Math.PI;
            t.Update(path[i], h);
            live.Add(t.ToolHeading);
        }
        var swept = ImplementSweptPath.Compute(path, RigGeometry.Geometry(c.Vehicle, c.Tool, 3.0));
        double worst = 0;
        for (int i = 300; i < live.Count; i++) worst = Math.Max(worst, Off(swept.ToolCenter[i].Heading, live[i]));
        Assert.That(worst, Is.LessThan(0.01), "degrees between the model and the tool position");
    }
}
