// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.SlideSimulator;

/// <summary>
/// A simulated tractor and implement on the ground: what the loop (<c>SlideSimulation</c> in the slide simulator) steps, samples and
/// scores. Two worlds implement it: <see cref="SlidingRig"/> (phase 2's, quasi-static, linear tyres: the world the
/// planner's slip coefficients were fitted on) and <see cref="DynamicRig"/> (phase 5b's, written apart from the
/// planner's equations: masses and yaw inertia, tyres that saturate and lose grip with load, load transfer, hitch play,
/// implement wheels pulled into old tracks). Angles: headings radians, 0 north, clockwise; wheel and attitude degrees;
/// slips radians, + right. One thread.
/// </summary>
public interface IRig
{
    TractorSpec Tractor { get; }
    ImplementSpec Implement { get; }
    ITerrain Terrain { get; }
    double StepSeconds { get; }

    /// <summary>The tractor's rear axle centre and heading.</summary>
    double E { get; }
    double N { get; }
    double Heading { get; }
    double WheelDeg { get; }
    /// <summary>The rear axle's travel against the heading.</summary>
    double RearSlip { get; }
    /// <summary>Radians a second, + turning right.</summary>
    double YawRate { get; }
    double Speed { get; set; }
    bool InWork { get; set; }
    /// <summary>The yaw rate against what the wheels say (1 as they say); NaN going straight or slow.</summary>
    double SteeringSlip { get; }
    /// <summary>The first trailed body's pull on the pin, newtons.</summary>
    double DrawbarPull { get; }

    double PinBehind { get; }
    (double E, double N) Pin { get; }
    (double Roll, double Pitch) TractorAttitude { get; }
    double GroundUnderTractor(double ahead, double right);
    (double E, double N, double Up) TractorAntenna { get; }
    (double E, double N, double Up, double Roll, double Pitch, double Heading)? ImplementAntenna { get; }
    (double E, double N, double Heading) WorkingPoint { get; }

    int TrailedBodies { get; }
    double BodyHeading(int i);
    double BodySlip(int i);
    (double Roll, double Pitch) BodyAttitude(int i);

    /// <summary>Put the rig at (e, n), heading <paramref name="headingDeg"/>, everything straight behind.</summary>
    void Place(double e, double n, double headingDeg, double speed);

    /// <summary>One step with the steering asked at <paramref name="commandDeg"/>.</summary>
    void Step(double commandDeg);
}
