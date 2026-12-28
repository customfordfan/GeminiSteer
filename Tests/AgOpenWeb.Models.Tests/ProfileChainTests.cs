// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>Passive implement steering, phase 8: the machine planned for is the operator's own profiles, every measure
/// taken from them and none guessed (<see cref="ProfileChain"/>).</summary>
public class ProfileChainTests
{
    private VehicleConfig _v = null!;
    private ToolConfig _t = null!;
    private ConnectionConfig _c = null!;
    private GuidanceConfig _g = null!;
    private AutoSteerConfig _a = null!;

    [SetUp]
    public void SetUp()
    {
        _v = new VehicleConfig { Wheelbase = 2.7, HitchLength = 1.7, MaxSteerAngle = 35, AntennaPivot = 1.1, AntennaHeight = 3.2 };
        _t = new ToolConfig { IsToolTrailing = true, IsToolRearFixed = false, IsToolFrontFixed = false, IsToolTBT = false, TrailingHitchLength = 4.15 };
        _c = new ConnectionConfig { ImplementGpsEnabled = true, ImplementGpsAntennaBehindHitch = 3.0, ImplementGpsAntennaHeight = 1.8 };
        _g = new GuidanceConfig();
        _a = new AutoSteerConfig { WheelSpeedDegS = 24 };
    }

    [Test]
    public void A_trailed_drill_is_its_profiles()
    {
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Is.Null);
        var p = ProfileChain.From(_v, _t, _c, _g, _a);
        Assert.That(p.Geometry.Kind, Is.EqualTo(ChainKind.Trailed));
        Assert.That(p.Geometry.Wheelbase, Is.EqualTo(2.7));
        Assert.That(p.Geometry.PinBehind, Is.EqualTo(1.7));
        Assert.That(p.Geometry.ToolToAxle, Is.EqualTo(4.15));
        Assert.That(p.Geometry.AntennaAhead, Is.EqualTo(1.1));
        Assert.That(p.Geometry.AntennaHeight, Is.EqualTo(3.2));
        Assert.That(p.Geometry.ImplementAntenna!.Value.Behind, Is.EqualTo(3.0));
        Assert.That(p.Geometry.ImplementAntenna!.Value.Height, Is.EqualTo(1.8));
        Assert.That(p.Steering.RateDegS, Is.EqualTo(24));
        Assert.That(p.MaxSteerDeg, Is.EqualTo(35));
        Assert.That(p.MaxJointDeg, Is.EqualTo(ProfileChain.DefaultMaxJointDeg));
    }

    [Test]
    public void A_tow_between_has_its_cart()
    {
        _t.IsToolTrailing = false; _t.IsToolTBT = true; _t.TankTrailingHitchLength = 0.2;
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Does.Contain("cart"));
        _t.TankTrailingHitchLength = 3.5;
        var p = ProfileChain.From(_v, _t, _c, _g, _a);
        Assert.That(p.Geometry.Kind, Is.EqualTo(ChainKind.TowBetween));
        Assert.That(p.Geometry.TankToAxle, Is.EqualTo(3.5));
        Assert.That(p.Geometry.Bodies, Is.EqualTo(2));
    }

    [Test]
    public void Mounted_implements_are_rigid_and_their_antenna_is_measured_from_the_hitch()
    {
        _t.IsToolTrailing = false; _t.IsToolRearFixed = true;
        _v.ThreePointHitchLength = 1.2; _t.WorkingPointFromHitch = 0.8;
        var rear = ProfileChain.From(_v, _t, _c, _g, _a);
        Assert.That(rear.Geometry.Kind, Is.EqualTo(ChainKind.RearMounted));
        Assert.That(rear.Geometry.MountedAlong, Is.EqualTo(-2.0).Within(1e-9));
        Assert.That(rear.Geometry.ImplementAntenna!.Value.Behind, Is.EqualTo(4.2).Within(1e-9));

        _t.IsToolRearFixed = false; _t.IsToolFrontFixed = true;
        _v.FrontHitchLength = 2.5;
        var front = ProfileChain.From(_v, _t, _c, _g, _a);
        Assert.That(front.Geometry.Kind, Is.EqualTo(ChainKind.FrontMounted));
        Assert.That(front.Geometry.MountedAlong, Is.EqualTo(3.3).Within(1e-9));
        Assert.That(front.Geometry.ImplementAntenna!.Value.Behind, Is.EqualTo(-5.5).Within(1e-9));
    }

    [Test]
    public void A_measure_not_set_is_a_reason_not_to_steer()
    {
        _c.ImplementGpsAntennaBehindHitch = 0;
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Does.Contain("antenna"));
        _c.ImplementGpsAntennaBehindHitch = 3;
        _t.TrailingHitchLength = 0.2;
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Does.Contain("Tool > Hitch"));
        _t.TrailingHitchLength = 4;
        _v.HitchLength = 0;
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Does.Contain("Vehicle > Hitch"));
        _v.HitchLength = 1.7;
        _c.ImplementGpsEnabled = false;
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Does.Contain("Implement GPS is off"));
    }

    [Test]
    public void Stanley_is_refused()
    {
        _g.IsPurePursuit = false;
        Assert.That(ProfileChain.WhyNot(_v, _t, _c, _g), Does.Contain("Pure Pursuit"));
    }

    [Test]
    public void The_steerings_reaction_is_taken_from_Tune_steering_and_held_to_a_most()
    {
        var log = new CalibrationLog(() => "Puma");
        Assert.That(ProfileChain.From(_v, _t, _c, _g, _a, log).Steering.DelayS, Is.EqualTo(SteeringResponse.Default.DelayS));
        int before = ProfileChain.Stamp(_v, _t, _c, _g, _a, log);
        log.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Taken, "").Value("reactionS", 0.19));
        Assert.That(ProfileChain.From(_v, _t, _c, _g, _a, log).Steering.DelayS, Is.EqualTo(0.19));
        Assert.That(ProfileChain.Stamp(_v, _t, _c, _g, _a, log), Is.Not.EqualTo(before), "a new reaction builds the chain again");
        log.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Taken, "").Value("reactionS", 1.5));
        Assert.That(ProfileChain.From(_v, _t, _c, _g, _a, log).Steering.DelayS, Is.EqualTo(ProfileChain.MaxDelayS));
    }

    [Test]
    public void The_wheels_speed_not_measured_is_the_default()
    {
        _a.WheelSpeedDegS = 0;
        Assert.That(ProfileChain.From(_v, _t, _c, _g, _a).Steering.RateDegS, Is.EqualTo(ProfileChain.DefaultWheelSpeedDegS));
    }

    [Test]
    public void The_largest_angle_to_the_tractor_is_the_joints_limit()
    {
        _t.TrailingMaxAngle = 60;
        Assert.That(ProfileChain.From(_v, _t, _c, _g, _a).MaxJointDeg, Is.EqualTo(60));
    }
}
