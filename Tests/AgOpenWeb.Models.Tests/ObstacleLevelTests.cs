// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// An obstacle's level (<see cref="BoundaryPolygon.Level"/>): soft, low (a ditch) or hard, kept as
/// <see cref="BoundaryPolygon.IsHard"/> and <see cref="BoundaryPolygon.IsLow"/>. A low obstacle is hard, so
/// every check that reads <see cref="BoundaryPolygon.IsHard"/> keeps the tractor and the implement out of
/// it as before; a soft one is never low. Fork only.
/// </summary>
public class ObstacleLevelTests
{
    [TestCase(ObstacleLevel.Soft, false, false)]
    [TestCase(ObstacleLevel.Low, true, true)]
    [TestCase(ObstacleLevel.Hard, true, false)]
    public void A_level_is_its_hard_and_low_flags(ObstacleLevel level, bool hard, bool low)
    {
        var p = new BoundaryPolygon { Level = level };
        Assert.That((p.IsHard, p.IsLow, p.Level), Is.EqualTo((hard, low, level)));
    }

    [Test]
    public void A_soft_obstacle_is_never_low()
    {
        var p = new BoundaryPolygon { IsLow = true };
        Assert.That(p.Level, Is.EqualTo(ObstacleLevel.Soft));
        Assert.That(p.IsLow, Is.False);

        p.IsHard = true;
        Assert.That(p.Level, Is.EqualTo(ObstacleLevel.Hard), "low is never set on a soft one");
    }

    [Test]
    public void A_low_obstacle_made_soft_and_hard_again_is_hard()
    {
        var p = new BoundaryPolygon { Level = ObstacleLevel.Low };
        p.IsHard = false;
        Assert.That(p.IsLow, Is.False);
        p.IsHard = true;
        Assert.That(p.Level, Is.EqualTo(ObstacleLevel.Hard), "a ditch is marked low on purpose, never by the hard flag");
    }

    [Test]
    public void A_new_obstacle_is_hard_not_low()
    {
        var b = new Boundary();
        var p = new BoundaryPolygon();
        b.AddNewObstacle(p);
        Assert.That(p.Level, Is.EqualTo(ObstacleLevel.Hard));

        var wasLow = new BoundaryPolygon { Level = ObstacleLevel.Low };
        b.AddNewObstacle(wasLow);
        Assert.That(wasLow.Level, Is.EqualTo(ObstacleLevel.Hard), "a polygon that was low is added hard too");
    }

    [TestCase("soft", ObstacleLevel.Soft)]
    [TestCase("low", ObstacleLevel.Low)]
    [TestCase("hard", ObstacleLevel.Hard)]
    public void A_level_has_a_name_for_web_commands(string name, ObstacleLevel level)
    {
        Assert.That(ObstacleLevelNames.Parse(name), Is.EqualTo(level));
        Assert.That(level.ToName(), Is.EqualTo(name));
    }

    [TestCase(ObstacleLevel.Hard, false, true)]
    [TestCase(ObstacleLevel.Hard, true, true)]
    [TestCase(ObstacleLevel.Low, false, true)]
    [TestCase(ObstacleLevel.Low, true, false)]
    [TestCase(ObstacleLevel.Soft, false, false)]
    [TestCase(ObstacleLevel.Soft, true, false)]
    public void Only_a_low_obstacle_is_left_to_an_implement_that_passes_over_low_ones(ObstacleLevel level, bool passesOver, bool hardForImplement)
    {
        var p = new BoundaryPolygon { Level = level };
        Assert.That(p.IsHardForImplement(passesOver), Is.EqualTo(hardForImplement));
        Assert.That(p.IsHard, Is.EqualTo(level != ObstacleLevel.Soft), "for the tractor a low obstacle stays hard");
    }

    [TestCase(true, false, false, false, true, Description = "rear fixed")]
    [TestCase(false, true, false, false, true, Description = "front fixed")]
    [TestCase(false, false, true, false, false, Description = "trailed: its wheels run on the ground")]
    [TestCase(false, false, false, true, false, Description = "TBT")]
    [TestCase(true, false, true, false, false, Description = "rear fixed and trailed (a file edited by hand): keeps out")]
    [TestCase(false, true, false, true, false, Description = "front fixed and TBT (a file edited by hand): keeps out")]
    public void Only_a_mounted_implement_passes_over_low_obstacles(bool rear, bool front, bool trailing, bool tbt, bool may)
    {
        var t = new Configuration.ToolConfig
        {
            IsToolRearFixed = rear, IsToolFrontFixed = front, IsToolTrailing = trailing, IsToolTBT = tbt,
            PassesOverLowObstacles = true,
        };
        Assert.That(t.MayPassOverLowObstacles, Is.EqualTo(may));
        t.PassesOverLowObstacles = false;
        Assert.That(t.MayPassOverLowObstacles, Is.False, "off in the profile, never");
    }

    [Test]
    public void A_new_tool_keeps_out_of_low_obstacles()
    {
        Assert.That(new Configuration.ToolConfig().PassesOverLowObstacles, Is.False);
    }

    [Test]
    public void A_name_that_is_no_level_is_none()
    {
        Assert.That(ObstacleLevelNames.Parse("ditch"), Is.Null);
        Assert.That(ObstacleLevelNames.Parse(null), Is.Null);
    }
}
