// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.YouTurn.Planner;

namespace AgOpenWeb.Services.Tests.Planner;

/// <summary>
/// The cases of issue #1031: what a tester saw on the farm's fields, each as the planner's inputs and the
/// place on a pass where it happened. The fields of <see cref="PlannerCorpus"/> are used where
/// the case is on one; Eucaliptal is not in the corpus and is here in its own metres (no place on
/// the ground); the pocket of #1017 is drawn.
/// <para>The rigs are the tester's: an 8 m sprayer boom on the front linkage and a 3 m trailed drill.</para>
/// </summary>
public static class FieldCases
{
    // ── The rigs ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The 8 m front boom: its working line <paramref name="ahead"/> metres ahead of the rear axle.</summary>
    public static ToolGeometry FrontBoom(double ahead) => new(ToolMount.FrontFixed, 8, 0, ahead, 0, 0, 0);

    /// <summary>The 3 m trailed drill: drawbar pin 1.54 m behind the axle, 4.15 m to the drill's
    /// wheels, the discs 1.6 m ahead of them.</summary>
    public static readonly ToolGeometry TrailedDrill = new(ToolMount.Trailing, 3, 0, -1.54, 4.15, -1.6, 0);

    public static PlannerInputs Inputs(IReadOnlyList<Vec2> fence, bool hard, IReadOnlyList<IReadOnlyList<Vec2>> obstacles,
        PlannerTrack track, ToolGeometry tool, double radius, double fromBoundary) => new(
        new PlannerField(fence, hard, obstacles),
        track,
        new PlannerRig(tool, PassSpacing: tool.Width),
        new TurnSettings(radius, fromBoundary, TurnSettings.DefaultMaxTurnLength));

    public static PlannerInputs Corpus(string field, int track, ToolGeometry tool, double radius, double fromBoundary, bool hard)
    {
        var f = PlannerCorpus.Field(field);
        return Inputs(f.Fence, hard, f.Obstacles, new PlannerTrack(f.Tracks[track].Points), tool, radius, fromBoundary);
    }

    // ── 1. Olival, 4 Dec: the first turn's side ─────────────────────────────────────────────────

    /// <summary>Olival, AB 159 deg, the boom 4.9 m ahead, radius 8 m, 2 m from the boundary, the
    /// fence hard. U-turns were switched on with the tractor on pass 1 going with the track (to
    /// the south end).</summary>
    public static PlannerInputs Olival => Corpus("Olival", 0, FrontBoom(4.9), 8, 2, hard: true);

    /// <summary>What was sprayed when U-turns were switched on: passes -8, -7 and 2 to 7, and pass 1
    /// being driven. Pass 0 was not.</summary>
    public static readonly int[] OlivalWorked = { -8, -7, 1, 2, 3, 4, 5, 6, 7 };

    public const int OlivalPass = 1;
    public const Along OlivalWay = Along.WithTrack;

    // ── 3. Couto Ribeira: the implement lands on the pass ───────────────────────────────────────

    /// <summary>Couto Ribeira, track "2 Norte AB 90 deg", the boom 4.7 m ahead, radius 5.4 m, 1.5 m from
    /// the boundary, the fence soft. The simulator drive of 26 Nov turned from pass 23 (24R) to
    /// pass 21 (22R).</summary>
    public static PlannerInputs CoutoBoom(bool hard = false) => Corpus("Couto Ribeira", 1, FrontBoom(4.7), 5.4, 1.5, hard);

    // ── 4. Eucaliptal, 3 Dec: a hard-fence corner mid-pass ──────────────────────────────────────

    /// <summary>Eucaliptal (3.3 ha, hard fence, four trees not drive-through), track "A+ 15:45" as
    /// the operator had it nudged, the trailed drill, radius 8 m, 2 m from the boundary. Pass -39
    /// (shown 39L) runs 8 cm beside the corner of a notch in the fence: the drill would be up to
    /// 1.25 m over the fence for about 12 m, with most of the pass beyond.</summary>
    public static PlannerInputs Eucaliptal => Inputs(
        Ring(EucaliptalFence), true,
        new[] { Ring(EucaliptalTree1), Ring(EucaliptalTree2), Ring(EucaliptalTree3), Ring(EucaliptalTree4) },
        // The operator's nudge of -128 m is 43 whole passes in the pass numbers and 1 m on the line.
        new PlannerTrack(new List<Vec3> { new(EucaliptalTrack[0], EucaliptalTrack[1], 0), new(EucaliptalTrack[2], EucaliptalTrack[3], 0) }, Nudge: 1),
        TrailedDrill, 8, 2);

    public const int EucaliptalPass = -39;

    /// <summary>The corner of the notch, in the field's metres.</summary>
    public static readonly Vec2 EucaliptalNotch = new(-78.45, -243.64);

    // ── 5. Couto Ribeira's ditch: a low obstacle ────────────────────────────────────────────────

    /// <summary>The ditch: Couto Ribeira's 150 m long, 3 m wide obstacle across the passes of track
    /// "1 Principal AB 119 deg" (the simulator drive of 30 Nov met it on pass -24, shown 24L).</summary>
    public static IReadOnlyList<Vec2> CoutoDitch =>
        PlannerCorpus.Field("Couto Ribeira").Obstacles.Single(o => Length(o) > 140);

    // ── #1017: a pocket ─────────────────────────────────────────────────────────────────────────

    /// <summary>The field of #1017's test: 100 by 300 m, an AB line north up x = 0, a 3 m tool 1 m
    /// behind the axle, radius 6 m, 2.8 m from the boundary. A bay comes in from the west fence, its
    /// tip 0.7 m west of pass -1 at <paramref name="tipNorthing"/>: beside a hard fence the tool
    /// does not fit past it, so pass -1 ends there.</summary>
    public static PlannerInputs Pocket(double tipNorthing, bool hard = true)
    {
        double tip = 1.5 - 3 - 0.7;
        var fence = new List<Vec2>
        {
            new(-60, -150), new(40, -150), new(40, 150), new(-60, 150),
            new(-60, tipNorthing + 30), new(tip, tipNorthing), new(-60, tipNorthing - 30),
        };
        return Inputs(fence, hard, new List<IReadOnlyList<Vec2>>(),
            new PlannerTrack(new List<Vec3> { new(0, -150, 0), new(0, 150, 0) }),
            new ToolGeometry(ToolMount.RearFixed, 3, 0, -1.0, 0, 0, 0), 6, 2.8);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    public static PassTable Table(PlannerInputs inputs) => PassTable.Build(inputs, AllowedArea.Build(inputs.Field));

    /// <summary>The planner the waiting tests ask. There is none before steps 1.5 to 1.7: make it here.</summary>
    public static ITurnPlanner Planner(PlannerInputs inputs) =>
        throw new NotImplementedException("The planner of steps 1.5 to 1.7 is not built yet.");

    /// <summary>Every stretch of these passes.</summary>
    public static HashSet<StretchId> StretchesOf(Func<int, IReadOnlyList<Stretch>> stretches, IEnumerable<int> passes) =>
        passes.SelectMany(p => stretches(p)).Select(s => s.Id).ToHashSet();

    /// <summary>Where a point is beside an AB line's passes: metres along from abreast of A (a pass's
    /// <c>s</c>) and metres to the right of A to B (a pass's offset).</summary>
    public static (double S, double Right) OnAbLine(PlannerInputs inputs, double e, double n)
    {
        var a = inputs.Track.Points[0];
        var b = inputs.Track.Points[1];
        double len = Math.Sqrt((b.Easting - a.Easting) * (b.Easting - a.Easting) + (b.Northing - a.Northing) * (b.Northing - a.Northing));
        double de = (b.Easting - a.Easting) / len, dn = (b.Northing - a.Northing) / len;
        double pe = e - a.Easting, pn = n - a.Northing;
        return (pe * de + pn * dn, pe * dn - pn * de);
    }

    private static IReadOnlyList<Vec2> Ring(double[] xy) =>
        Enumerable.Range(0, xy.Length / 2).Select(i => new Vec2(xy[2 * i], xy[2 * i + 1])).ToList();

    private static double Length(IReadOnlyList<Vec2> ring) =>
        Math.Max(ring.Max(p => p.Easting) - ring.Min(p => p.Easting), ring.Max(p => p.Northing) - ring.Min(p => p.Northing));

    // ── Eucaliptal in its own metres (the app's local plane about the field's origin) ───────────

    private static readonly double[] EucaliptalFence =
    {
        -5.59, -0.11, -8.84, -2.69, -15.79, -7.65, -20.02, -11.04, -33.71, -23.25, -39.74, -28.28,
        -64.18, -49.84, -82.93, -66.06, -117.96, -98.92, -134.38, -115.46, -141.02, -121.25, -146.36, -125.08,
        -151.78, -129.56, -153.10, -131.54, -154.07, -133.79, -154.50, -136.37, -154.45, -138.66, -154.27, -139.70,
        -153.65, -141.95, -151.57, -147.48, -149.60, -157.49, -146.57, -169.31, -144.96, -174.73, -143.00, -180.11,
        -141.24, -184.36, -140.31, -187.38, -136.04, -199.35, -133.15, -209.90, -127.80, -231.85, -123.52, -248.06,
        -119.68, -267.68, -117.79, -281.34, -117.30, -283.64, -116.44, -285.98, -115.18, -288.01, -113.60, -289.92,
        -108.69, -294.95, -106.12, -297.44, -105.26, -298.07, -102.27, -299.69, -100.05, -300.51, -97.64, -300.87,
        -95.62, -300.84, -93.10, -300.54, -89.78, -299.57, -87.12, -297.83, -84.30, -295.62, -79.48, -292.80,
        -74.79, -289.76, -71.73, -286.66, -70.63, -284.59, -70.02, -281.41, -70.13, -279.21, -70.63, -276.87,
        -71.60, -274.66, -73.59, -271.88, -76.41, -265.92, -80.05, -256.82, -81.66, -251.77, -80.78, -247.41,
        -78.45, -243.64, -75.88, -241.59, -73.30, -239.78, -71.34, -238.88, -70.27, -238.93, -67.15, -239.92,
        -64.73, -239.63, -61.78, -238.56, -55.96, -235.18, -49.47, -229.52, -44.82, -226.40, -40.35, -222.84,
        -38.44, -221.82, -34.89, -219.28, -31.23, -216.36, -25.01, -211.84, -14.08, -204.41, -3.49, -198.43,
        -0.71, -196.24, 1.81, -193.92, 4.38, -191.39, 7.75, -187.19, 9.64, -184.43, 13.10, -178.80,
        14.08, -176.46, 14.71, -174.13, 15.68, -168.64, 16.73, -164.56, 18.82, -158.30, 20.86, -153.22,
        25.10, -144.20, 28.93, -140.42, 29.69, -139.54, 30.27, -138.47, 30.52, -137.38, 30.58, -134.03,
        30.75, -133.04, 31.82, -128.90, 33.18, -122.55, 34.21, -119.49, 34.92, -118.69, 35.26, -117.69,
        35.45, -115.46, 35.25, -112.04, 34.86, -109.79, 34.88, -108.75, 35.24, -104.44, 36.16, -101.09,
        36.96, -95.57, 40.33, -80.91, 42.15, -74.85, 43.65, -70.66, 44.09, -67.35, 44.14, -65.02,
        43.51, -61.68, 40.92, -54.38, 39.92, -52.32, 39.63, -51.30, 38.84, -41.70, 38.07, -39.55,
        37.80, -37.42, 38.10, -35.26, 38.81, -33.23, 39.81, -31.34, 41.50, -28.68, 42.41, -26.67,
        42.61, -25.53, 42.67, -23.40, 42.26, -21.29, 41.79, -20.18, 40.44, -17.98, 38.85, -16.14,
        37.98, -15.39, 34.24, -13.11, 31.43, -10.99, 26.03, -7.49, 23.63, -5.22, 15.87, -0.66,
        14.77, -0.18, 12.51, 0.40, 3.45, 0.83, 1.34, 0.88
    };

    private static readonly double[] EucaliptalTree1 =
    {
        -3.41, -116.03, -5.07, -114.74, -5.44, -113.78, -5.42, -111.63, -4.37, -109.91, -2.76, -108.56,
        -2.10, -107.79, -0.40, -106.52, 3.09, -102.59, 3.90, -102.01, 4.93, -101.77, 5.96, -101.89,
        6.86, -102.34, 7.60, -103.10, 8.36, -105.04, 8.56, -106.05, 8.44, -108.12, 7.88, -108.96,
        7.19, -109.69, 6.27, -110.09, 3.19, -110.59
    };

    private static readonly double[] EucaliptalTree2 =
    {
        29.12, -76.29, 28.36, -75.45, 26.62, -70.53, 25.15, -67.75, 22.23, -63.23, 21.88, -61.18,
        21.25, -59.06, 21.17, -58.05, 21.33, -56.98, 22.71, -55.40, 24.16, -55.28, 24.99, -55.90,
        26.21, -57.54, 27.27, -60.55, 27.30, -61.66, 28.00, -64.75, 32.20, -71.86, 32.65, -73.87,
        32.24, -74.82
    };

    private static readonly double[] EucaliptalTree3 =
    {
        11.18, -142.13, 11.76, -143.00, 11.95, -144.07, 11.99, -145.19, 12.52, -148.36, 12.33, -149.47,
        10.74, -153.41, 9.33, -154.90, 8.35, -155.49, 7.25, -155.72, 6.32, -156.14, 3.20, -156.89,
        1.13, -157.31, -0.02, -157.37, -2.08, -156.88, -4.95, -155.32, -7.21, -153.16, -7.82, -152.27,
        -8.18, -151.28, -8.30, -150.17, -8.10, -149.14, -5.67, -146.99, -4.74, -146.45, -2.71, -145.97,
        -1.67, -145.47, -0.87, -144.72, 0.92, -143.63, 2.98, -142.98, 5.06, -142.68, 7.11, -142.10,
        9.23, -141.91
    };

    private static readonly double[] EucaliptalTree4 =
    {
        0.87, -22.97, 1.59, -22.20, 2.60, -21.84, 3.62, -21.64, 5.68, -21.64, 11.84, -22.87,
        13.83, -23.40, 14.68, -24.04, 15.15, -24.95, 14.95, -25.93, 14.31, -26.72, 13.41, -27.19,
        10.45, -28.35, 8.40, -28.87, 6.44, -29.69, 5.35, -29.93, 4.28, -29.93, 2.00, -27.76,
        1.60, -26.78, 1.49, -25.73, 1.64, -23.66
    };

    // Track "A+ 15:45": A, B
    private static readonly double[] EucaliptalTrack = { 4.62, 1.88, -66.00, -68.91 };
}
