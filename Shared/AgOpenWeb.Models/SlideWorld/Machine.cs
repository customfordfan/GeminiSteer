// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.SlideSimulator;

/// <summary>How an implement rides on the tractor: the plan's three kinds of linkage, with the 3-point and the front
/// hitch apart.</summary>
public enum Linkage
{
    /// <summary>On the rear 3-point linkage, rigid (no joint).</summary>
    RearMounted,
    /// <summary>On the front linkage, rigid (no joint).</summary>
    FrontMounted,
    /// <summary>Trailed from the drawbar pin (one joint).</summary>
    Drawbar,
    /// <summary>Trailed from the 3-point lower links (one joint, a short one).</summary>
    SemiMounted,
    /// <summary>A tank trailed from the drawbar and the tool trailed from the tank (two joints).</summary>
    TowBetween,
}

/// <summary>The tractor, as the simulator drives it. Lengths in metres, masses in kilograms, angles in degrees.
/// Cornering stiffness is a share of the load on the axle per radian of slip: 5 to 7 for farm tyres on firm soil.</summary>
public sealed record TractorSpec
{
    public double Wheelbase { get; init; } = 3.0;
    public double Track { get; init; } = 1.93;
    public double Mass { get; init; } = 10500;
    /// <summary>The centre of mass ahead of the rear axle.</summary>
    public double CgAhead { get; init; } = 1.25;
    public double FrontCornering { get; init; } = 5.5;
    public double RearCornering { get; init; } = 6.5;
    /// <summary>How far a tyre rolls before its side force follows a change of slip.</summary>
    public double RelaxationLength { get; init; } = 0.6;
    /// <summary>The drawbar pin behind the rear axle.</summary>
    public double DrawbarBehind { get; init; } = 1.30;
    /// <summary>The 3-point lower link balls behind the rear axle.</summary>
    public double ThreePointBehind { get; init; } = 1.05;
    /// <summary>The front linkage ahead of the front axle.</summary>
    public double FrontHitchAhead { get; init; } = 1.3;
    public double AntennaAhead { get; init; } = 1.6;
    public double AntennaRight { get; init; }
    public double AntennaHeight { get; init; } = 3.3;
    public double MaxSteerDeg { get; init; } = 38;
    /// <summary>The steering: how fast the wheels turn, how late they start, how much of the angle asked they reach.</summary>
    public SteeringSpec Steering { get; init; } = new();

    /// <summary>A 200 hp row-crop tractor with front-wheel assist.</summary>
    public static TractorSpec RowCrop => new();

    /// <summary>The same tractor with its physics <paramref name="share"/> off what was measured (0.4: 40 %), the way a
    /// planner set up from the specs would meet it: + softer tyres, more mass, slower steering; - the other way. The
    /// lengths stay (they are measured with a tape). Simulator-only.</summary>
    public TractorSpec PhysicsOff(double share)
    {
        double k = 1 + share;
        return this with
        {
            FrontCornering = FrontCornering / k, RearCornering = RearCornering / k, Mass = Mass * k,
            RelaxationLength = RelaxationLength * k,
            Steering = Steering with { RateDegS = Steering.RateDegS / k, LagS = Steering.LagS * k, DelayS = Steering.DelayS * k },
        };
    }
}

/// <summary>The steering valve or motor at the wheels.</summary>
/// <param name="RateDegS">The fastest the wheels turn.</param>
/// <param name="LagS">The wheels' lag behind the angle asked (first order).</param>
/// <param name="DelayS">Dead time before the wheels start to follow.</param>
/// <param name="Reach">The share of the angle asked the wheels reach (1 all of it; 0.85 a steering that misses).</param>
public sealed record SteeringSpec(double RateDegS = 30, double LagS = 0.12, double DelayS = 0.05, double Reach = 1.0);

/// <summary>A trailed body: an implement, or a tow-between's tank. Distances are behind its pin (the joint it turns
/// about), along its centre line.</summary>
public sealed record TrailedSpec
{
    public double Mass { get; init; } = 6000;
    /// <summary>The pin to the axle its wheels turn on.</summary>
    public double ToAxle { get; init; } = 5.0;
    /// <summary>The pin to its centre of mass.</summary>
    public double ToCg { get; init; } = 4.3;
    /// <summary>The share of its weight its own wheels carry (the rest rides on the pin).</summary>
    public double WheelShare { get; init; } = 0.85;
    public double WheelTrack { get; init; } = 3.0;
    public double Cornering { get; init; } = 5.0;
    /// <summary>The pin to the openers (or tines, discs) that work the ground.</summary>
    public double ToOpeners { get; init; } = 4.0;
    /// <summary>The openers' grip sideways in work, newtons per radian of slip.</summary>
    public double OpenerStiffness { get; init; }
    /// <summary>A side pull the openers give in work, newtons, + right (single-disc openers all angled one way).</summary>
    public double OpenerSidePull { get; init; }
    /// <summary>The pull it takes in work, newtons.</summary>
    public double Draft { get; init; }
    /// <summary>Rolling resistance, a share of the weight on its wheels.</summary>
    public double RollingResistance { get; init; } = 0.08;
    /// <summary>The pin to the hitch the next body is trailed from (a tow-between's tank).</summary>
    public double ToRearHitch { get; init; }
    /// <summary>The largest angle to the body ahead, degrees.</summary>
    public double MaxAngleDeg { get; init; } = 80;

    /// <summary>The same body with its physics <paramref name="share"/> off (see <see cref="TractorSpec.PhysicsOff"/>):
    /// + softer tyres and openers, more mass, draft and side pull.</summary>
    public TrailedSpec PhysicsOff(double share)
    {
        double k = 1 + share;
        return this with
        {
            Mass = Mass * k, Cornering = Cornering / k, OpenerStiffness = OpenerStiffness / k,
            OpenerSidePull = OpenerSidePull * k, Draft = Draft * k, RollingResistance = RollingResistance * k,
        };
    }
}

/// <summary>The implement: its linkage, its working width and where it works, the trailed bodies of a trailed one, a
/// mounted one's mass and sway, and the receiver on it.</summary>
public sealed record ImplementSpec
{
    public string Name { get; init; } = "implement";
    public Linkage Linkage { get; init; } = Linkage.Drawbar;
    public double Width { get; init; } = 12.2;

    /// <summary>A trailed implement's body (the tool, behind the tank on a tow-between).</summary>
    public TrailedSpec Tool { get; init; } = new();
    /// <summary>A tow-between's tank, between the tractor and the tool.</summary>
    public TrailedSpec? Tank { get; init; }
    /// <summary>A trailed tool: the pin to its working line.</summary>
    public double ToWork { get; init; } = 4.0;

    /// <summary>A mounted implement: its working line from its hitch point (the lower links, or the front linkage),
    /// out from the tractor.</summary>
    public double MountedReach { get; init; } = 1.5;
    public double MountedMass { get; init; } = 1800;
    public double MountedOpenerStiffness { get; init; }
    public double MountedOpenerSidePull { get; init; }
    /// <summary>How far a mounted implement can sway sideways (unlocked check chains); 0 locked.</summary>
    public double SwayPlay { get; init; }

    /// <summary>The receiver on the implement (null: none fitted). Behind the pin of the body it is on (the tool),
    /// right of its centre line and up from the ground; on a mounted implement, behind its hitch point.</summary>
    public AntennaSpec? Antenna { get; init; } = new(4.6, 0, 2.0);

    public bool Trailed => Linkage is Linkage.Drawbar or Linkage.SemiMounted or Linkage.TowBetween;

    /// <summary>A rear 3-point tool: a 6 m field cultivator, its tines holding it in the ground.</summary>
    public static ImplementSpec ThreePointTool => new()
    {
        Name = "3-point cultivator 6 m",
        Linkage = Linkage.RearMounted,
        Width = 6,
        MountedReach = 1.6,
        MountedMass = 1600,
        MountedOpenerStiffness = 120_000,
        Antenna = null,
    };

    /// <summary>A 16-row 30-inch drawbar planter: wheels on its toolbar, the row units just ahead of them.</summary>
    public static ImplementSpec DrawbarPlanter => new()
    {
        Name = "16-row drawbar planter",
        Linkage = Linkage.Drawbar,
        Width = 12.19,
        ToWork = 5.4,
        Tool = new TrailedSpec
        {
            Mass = 7500, ToAxle = 5.9, ToCg = 5.5, WheelShare = 0.8, WheelTrack = 3.0, Cornering = 4.5,
            ToOpeners = 5.4, OpenerStiffness = 90_000, OpenerSidePull = 300, Draft = 22_000,
        },
        Antenna = new AntennaSpec(5.6, 0, 2.2),
    };

    /// <summary>A tow-between air seeder: the cart behind the tractor, the drill behind the cart.</summary>
    public static ImplementSpec TowBetweenSeeder => new()
    {
        Name = "tow-between air seeder",
        Linkage = Linkage.TowBetween,
        Width = 12.2,
        ToWork = 6.0,
        Tank = new TrailedSpec
        {
            Mass = 9000, ToAxle = 4.5, ToCg = 4.2, WheelShare = 0.9, WheelTrack = 3.4, Cornering = 5.0, ToRearHitch = 6.0,
            ToOpeners = 4.5,
        },
        Tool = new TrailedSpec
        {
            Mass = 9000, ToAxle = 7.0, ToCg = 5.5, WheelShare = 0.9, WheelTrack = 6.0, Cornering = 4.5,
            ToOpeners = 6.0, OpenerStiffness = 150_000, Draft = 30_000,
        },
        Antenna = new AntennaSpec(6.5, 0, 2.0),
    };

    /// <summary>A semi-mounted no-till drill on the lower links, its wheels 4 m behind them.</summary>
    public static ImplementSpec SemiMountedDrill => new()
    {
        Name = "semi-mounted drill 4 m",
        Linkage = Linkage.SemiMounted,
        Width = 4,
        ToWork = 2.6,
        Tool = new TrailedSpec
        {
            Mass = 4500, ToAxle = 4.15, ToCg = 3.2, WheelShare = 0.75, WheelTrack = 2.6, Cornering = 5.0,
            ToOpeners = 2.6, OpenerStiffness = 60_000, Draft = 9_000,
        },
        Antenna = new AntennaSpec(3.0, 0, 1.8),
    };

    /// <summary>A front-mounted sprayer boom, 8 m, its spray line 2.5 m ahead of the front axle.</summary>
    public static ImplementSpec FrontBoom => new()
    {
        Name = "front boom 8 m",
        Linkage = Linkage.FrontMounted,
        Width = 8,
        MountedReach = 1.2,
        MountedMass = 900,
        Antenna = null,
    };

    /// <summary>The same implement with its physics <paramref name="share"/> off (see <see cref="TractorSpec.PhysicsOff"/>).</summary>
    public ImplementSpec PhysicsOff(double share)
    {
        double k = 1 + share;
        return this with
        {
            Tool = Tool.PhysicsOff(share), Tank = Tank?.PhysicsOff(share),
            MountedMass = MountedMass * k, MountedOpenerStiffness = MountedOpenerStiffness / k,
            MountedOpenerSidePull = MountedOpenerSidePull * k,
        };
    }
}

/// <summary>An antenna on a body: <paramref name="Behind"/> its hitch point (forward of it for a front-mounted one),
/// <paramref name="Right"/> of its centre line, <paramref name="Height"/> over the ground.</summary>
public sealed record AntennaSpec(double Behind, double Right, double Height);
