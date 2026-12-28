// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// The net under a hard outer boundary when no U-turn is planned or driven: an end of the
/// implement heading out across the fence within the look-ahead takes AutoSteer off with the
/// alarm, while the operator can still stop or steer away. A U-turn keeps the implement off a
/// hard fence, and so does the S AutoSteer drives onto a line beside it (<see cref="SideStep"/>);
/// otherwise AutoSteer steers the shortest way onto a line. Switched on in a corner of the field
/// with the line moved five passes over, it swung an 8 m front boom 0.9 m over the fence
/// (Tapada da Casa, simulator). The look-ahead follows the curve the tractor is steering
/// (<see cref="HeadingOut(BoundaryPolygon, Vec3, double, double, double, Vec3, double)"/>): straight
/// ahead leaves a bend, and on the first lap of a boundary curve, the boom's end on the fence, it took
/// AutoSteer off at a bend with the tractor on the line. Fork only.
/// <para>The same look-ahead for a hard obstacle (<see cref="HeadingIn"/>), used while AutoSteer is
/// bringing the tractor onto a line from the side: on the line the pass itself keeps the implement
/// out of a hard obstacle (its turn line, or the bend round it), off it nothing did. The line moved a
/// pass over beside a hard obstacle took the end of a 12 m boom, 4.5 m ahead of the pivot, 1.2 m into
/// it, the tractor crossing 50° off the passes (the beta robot, simulator).</para>
/// <para>On the line too for a hard obstacle the pass turns at, with <see cref="In"/> for an implement
/// already in it: the turn before the obstacle keeps the implement out, and AutoSteer engaged inside
/// its turn line, on a pass that goes by beside it, had no turn there and nothing ahead of the tractor.
/// A 6 m implement was driven 50 m with its end 2 m inside a hard obstacle a metre beside the pass
/// (the beta robot on Quinta Torta, simulator).</para>
/// <para><see cref="In"/> is asked for every hard obstacle not driven through, wherever the tractor is
/// from the line: a tractor between a Go around bend's safety margin and "off the line" had spent the
/// margin and nothing looked (the beta robot on Olival, simulator: a 12 m implement 0.4 m in one).</para>
/// </summary>
public static class HardFenceGuard
{
    /// <summary>Seconds of travel looked ahead.</summary>
    public const double LookAheadSeconds = 2.0;

    /// <summary>Shorter than this (slower than walking pace) nothing is looked at.</summary>
    public const double MinLookAhead = 1.0;

    /// <summary>Faster than this (m/s) the tractor is moving: off the line, beside a hard obstacle,
    /// it then looks <see cref="MinLookAhead"/> ahead at least. Slower it is parked, heading nowhere.</summary>
    public const double MovingSpeed = 0.1;

    /// <summary>
    /// How far outside the fence an implement end must be going for it to count: a fence drawn
    /// on a photo is a little off the ground, and an implement working along it brushes it.
    /// </summary>
    public const double Margin = 0.5;

    /// <summary>Going out by less than this over the look-ahead is driving along the fence, not out across it.</summary>
    private const double Rising = 0.05;

    /// <summary>Points looked at along the look-ahead: a fence that bulges in and out again between here and there counts.</summary>
    private const int Samples = 4;

    /// <summary>
    /// How far outside <paramref name="outer"/> an end of the implement will be within
    /// <paramref name="lookAhead"/> metres along <paramref name="toolHeading"/>, when it is going out
    /// across it: further out there than <see cref="Margin"/> and further than it is now. 0 otherwise.
    /// The ends are <paramref name="reach"/> either side of <paramref name="toolCentre"/>, across the heading.
    /// </summary>
    public static double HeadingOut(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach, double lookAhead)
        => HeadingOut(outer, toolCentre, toolHeading, reach, lookAhead, default, 0);

    /// <summary>
    /// How far <paramref name="point"/> lies ahead of (<paramref name="easting"/>, <paramref name="northing"/>)
    /// along <paramref name="heading"/> (radians, 0 = north); negative behind. The pipeline stops the look-ahead
    /// at the start of a U-turn planned ahead, which keeps the implement off the fence from there, only while the
    /// tractor can still join that turn by driving on: going within 45° of the way the turn sets off, the pivot
    /// before the start along the turn's way in (the line through its start the way it sets off) and within 1.5 m
    /// of it, and the start ahead and within 1.5 m of the tractor's way ahead (the line along its heading); never
    /// under <see cref="MinLookAhead"/> while the whole look reaches it. Any other turn leaves the look whole
    /// (GpsPipelineService.LookToTurnToJoin, GoAroundOffLine).
    /// </summary>
    public static double AheadOf(Vec3 point, double easting, double northing, double heading)
        => (point.Easting - easting) * Math.Sin(heading) + (point.Northing - northing) * Math.Cos(heading);

    /// <summary>Below this curvature (1/m: a radius over 10 km) the tractor is going straight.</summary>
    private const double Straight = 1e-4;

    /// <summary>
    /// As <see cref="HeadingOut(BoundaryPolygon, Vec3, double, double, double)"/>, along the curve the
    /// tractor is steering: the ends turn with it about its turning centre, 1/<paramref name="curvature"/>
    /// (+ = to the right) to the side of <paramref name="pivot"/>, by the angle it turns over the
    /// look-ahead. A front or rear implement is part of the tractor and goes exactly there. Going
    /// straight, the ends go along <paramref name="toolHeading"/>, as without a curve. A trailed or TBT
    /// implement, given its <paramref name="trail"/>, is pulled along that curve as the tool position
    /// pulls it (<see cref="Trail"/>): turned with the tractor, it was taken 1 to 3 m outside the circle
    /// it cuts in on.
    /// </summary>
    public static double HeadingOut(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach, double lookAhead,
        Vec3 pivot, double curvature, Trail? trail = null)
        => HeadingOut(outer, toolCentre, toolHeading, reach, lookAhead, pivot, Steering.Constant(curvature), trail);

    /// <summary>
    /// As <see cref="HeadingOut(BoundaryPolygon, Vec3, double, double, double, Vec3, double, Trail?)"/>, with the
    /// wheels turning over the look-ahead as <paramref name="steering"/> says: from where they are now towards the
    /// angle the line asks, no faster than the steering turns them. Fork only.
    /// </summary>
    public static double HeadingOut(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach, double lookAhead,
        Vec3 pivot, in Steering steering, Trail? trail = null)
    {
        if (outer.Points.Count < 3 || lookAhead < MinLookAhead) return 0;
        double worst = HeadingOut(outer, toolCentre, toolHeading, reach, lookAhead, pivot, steering, trail, holdSlide: false);
        return trail is { Slides: true }
            ? Math.Max(worst, HeadingOut(outer, toolCentre, toolHeading, reach, lookAhead, pivot, steering, trail, holdSlide: true))
            : worst;
    }

    private static double HeadingOut(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach, double lookAhead,
        Vec3 pivot, in Steering steering, Trail? trail, bool holdSlide)
    {
        var sweep = new RigSweep(toolCentre, toolHeading, pivot, steering, trail, holdSlide);
        double nowLeft = OutsideBy(outer, toolCentre.Easting - reach * sweep.RightE, toolCentre.Northing - reach * sweep.RightN);
        double nowRight = OutsideBy(outer, toolCentre.Easting + reach * sweep.RightE, toolCentre.Northing + reach * sweep.RightN);
        double worst = 0;
        for (int k = 1; k <= Samples; k++)
        {
            sweep.To(lookAhead * k / Samples);
            for (int side = -1; side <= 1; side += 2)
            {
                double ahead = OutsideBy(outer, sweep.CentreE + side * reach * sweep.RightE, sweep.CentreN + side * reach * sweep.RightN);
                if (ahead > Margin && ahead > (side < 0 ? nowLeft : nowRight) + Rising) worst = Math.Max(worst, ahead);
            }
        }
        return worst;
    }

    /// <summary>A point of the implement at most this far from the next, along the look-ahead and across the
    /// implement, is looked at for an obstacle. A metre apart, a hard strip 0.6 to 1.6 m across (a ditch
    /// drawn narrow) could lie between two points with neither of them <see cref="ObstacleMargin"/> in it,
    /// the implement over it and AutoSteer left on (Sourcery on fork #317, #291). A quarter of a metre apart,
    /// any part of an obstacle 0.43 m or more in is seen (the depth changes by no more than the step between
    /// two points, half a step from the nearer one). Fork only.</summary>
    internal const double ObstacleStep = 0.25;

    /// <summary>How far inside an obstacle a point of the implement must be going for it to count: less
    /// than the fence's <see cref="Margin"/>, a tree being a circle a metre or two across.</summary>
    public const double ObstacleMargin = 0.3;

    /// <summary>
    /// How far inside <paramref name="obstacle"/> a point of the implement will be within
    /// <paramref name="lookAhead"/> metres along the curve the tractor is steering, when it is going
    /// into it: further in there than <see cref="ObstacleMargin"/> and further than it is now. 0 otherwise.
    /// The implement is the line <paramref name="reach"/> either side of <paramref name="toolCentre"/>,
    /// across <paramref name="toolHeading"/>, looked at every <see cref="ObstacleStep"/> along it and along
    /// the look-ahead; the curve, and a trailed implement's <paramref name="trail"/>, as in
    /// <see cref="HeadingOut(BoundaryPolygon, Vec3, double, double, double, Vec3, double, Trail?)"/>.
    /// </summary>
    public static double HeadingIn(BoundaryPolygon obstacle, Vec3 toolCentre, double toolHeading, double reach, double lookAhead,
        Vec3 pivot, double curvature, Trail? trail = null)
        => HeadingIn(obstacle, toolCentre, toolHeading, reach, lookAhead, pivot, Steering.Constant(curvature), trail);

    /// <summary>
    /// As <see cref="HeadingIn(BoundaryPolygon, Vec3, double, double, double, Vec3, double, Trail?)"/>, with the
    /// wheels turning over the look-ahead as <paramref name="steering"/> says (<see cref="Steering"/>). Fork only.
    /// </summary>
    public static double HeadingIn(BoundaryPolygon obstacle, Vec3 toolCentre, double toolHeading, double reach, double lookAhead,
        Vec3 pivot, in Steering steering, Trail? trail = null)
    {
        if (obstacle.Points.Count < 3 || lookAhead < MinLookAhead) return 0;
        double worst = HeadingIn(obstacle, toolCentre, toolHeading, reach, lookAhead, pivot, steering, trail, holdSlide: false);
        return trail is { Slides: true }
            ? Math.Max(worst, HeadingIn(obstacle, toolCentre, toolHeading, reach, lookAhead, pivot, steering, trail, holdSlide: true))
            : worst;
    }

    private static double HeadingIn(BoundaryPolygon obstacle, Vec3 toolCentre, double toolHeading, double reach, double lookAhead,
        Vec3 pivot, in Steering steering, Trail? trail, bool holdSlide)
    {
        var box = Box.Of(obstacle);
        var sweep = new RigSweep(toolCentre, toolHeading, pivot, steering, trail, holdSlide);
        int parts = Math.Max(1, (int)Math.Ceiling(2 * reach / ObstacleStep));
        int steps = Math.Max(Samples, (int)Math.Ceiling(lookAhead / ObstacleStep));
        // How deep each point of the implement is now (0 for all of it away from the obstacle).
        Span<double> now = parts < 512 ? stackalloc double[parts + 1] : new double[parts + 1];
        now.Clear();
        if (box.Near(sweep.CentreE, sweep.CentreN, reach))
            for (int i = 0; i <= parts; i++)
            {
                double across = -reach + 2 * reach * i / parts;
                now[i] = InsideBy(obstacle, sweep.CentreE + across * sweep.RightE, sweep.CentreN + across * sweep.RightN);
            }
        double worst = 0;
        for (int k = 1; k <= steps; k++)
        {
            sweep.To(lookAhead * k / steps);
            if (!box.Near(sweep.CentreE, sweep.CentreN, reach)) continue;
            for (int i = 0; i <= parts; i++)
            {
                double across = -reach + 2 * reach * i / parts;
                double ahead = InsideBy(obstacle, sweep.CentreE + across * sweep.RightE, sweep.CentreN + across * sweep.RightN);
                if (ahead > ObstacleMargin && ahead > now[i] + Rising) worst = Math.Max(worst, ahead);
            }
        }
        return worst;
    }

    /// <summary>
    /// How far inside <paramref name="obstacle"/> the deepest point of the implement is now, 0 with none
    /// in it. The implement as in <see cref="HeadingIn"/>: the line <paramref name="reach"/> either side
    /// of <paramref name="toolCentre"/>, across <paramref name="toolHeading"/>, a point every <see cref="ObstacleStep"/>.
    /// </summary>
    public static double In(BoundaryPolygon obstacle, Vec3 toolCentre, double toolHeading, double reach)
    {
        if (obstacle.Points.Count < 3) return 0;
        if (!Box.Of(obstacle).Near(toolCentre.Easting, toolCentre.Northing, reach)) return 0;
        double rightE = Math.Cos(toolHeading), rightN = -Math.Sin(toolHeading);
        int parts = Math.Max(1, (int)Math.Ceiling(2 * reach / ObstacleStep));
        double worst = 0;
        for (int i = 0; i <= parts; i++)
        {
            double across = -reach + 2 * reach * i / parts;
            worst = Math.Max(worst, InsideBy(obstacle, toolCentre.Easting + across * rightE, toolCentre.Northing + across * rightN));
        }
        return worst;
    }

    /// <summary>
    /// How far inside <paramref name="obstacle"/> the point (<paramref name="e"/>, <paramref name="n"/>) is now, 0
    /// outside it, and no number (NaN) when that can't be read: a point, or a corner of the outline, that is no number
    /// (such an outline has no box or inside to judge by, <see cref="BoundaryPolygon.IsFinite"/>). The tractor's pivot,
    /// for the guard that takes AutoSteer off with the tractor in an obstacle
    /// (<c>GpsPipelineService.TractorInObstacle</c>). The box and the inside are read from the obstacle's own index,
    /// built once per outline (<see cref="BoundaryPolygon.BoxOverlaps"/>, <see cref="BoundaryPolygon.IsPointInside"/>),
    /// so a point outside costs no walk of its corners at each fix; only a point inside walks its edges for the depth
    /// (Sourcery on fork #696). Fork only.
    /// </summary>
    public static double PointIn(BoundaryPolygon obstacle, double e, double n)
    {
        if (obstacle.Points.Count < 3) return 0;
        if (!double.IsFinite(e) || !double.IsFinite(n) || !obstacle.IsFinite) return double.NaN;
        if (!obstacle.BoxOverlaps(e, e, n, n)) return 0;
        return InsideBy(obstacle, e, n);
    }

    /// <summary>Half the widest implement the settings take: 64 sections of 50 m (<see cref="ToolConfig.MaxSections"/>,
    /// <c>VehicleToolLimits</c>' section width). A reach past it is no implement: <see cref="Over"/> and
    /// <see cref="OverEach"/> read it as no number, as its points could not be counted (an integer count of points
    /// for a reach of a million kilometres ran over, and two points were looked at, a plausible distance that missed
    /// the fence between them: Sourcery on fork #686). At a point every <see cref="ObstacleStep"/> it is 12 801 points
    /// at most. Fork only.</summary>
    public const double MostReach = ToolConfig.MaxSections * 50.0 / 2;

    /// <summary>
    /// How far outside <paramref name="outer"/> (a hard fence) the furthest point of the implement is now,
    /// 0 with all of it inside; NaN for a place or a heading that is no number, and for a reach wider than any
    /// implement (<see cref="MostReach"/>). The implement as in <see cref="In"/>: the line <paramref name="reach"/>
    /// either side of <paramref name="toolCentre"/>, across <paramref name="toolHeading"/>, a point every
    /// <see cref="ObstacleStep"/> (<see cref="OverEach"/>), so a spike of the fence between the implement's two ends is
    /// seen. How far a place is outside changes by no more than the distance moved, so no point of the implement is more
    /// than half a step (0.125 m) further outside than the nearer of the two points looked at either side of it: a notch
    /// of the fence narrower than a step, between two points inside, takes no point of the implement more than 0.125 m
    /// over, and the in-turn check (each point against its own start) stops at most a step (0.25 m) past its margin
    /// (Sourcery on fork #686). Nothing is looked at ahead. A reach that is no number or below 0 is the centre alone. It allocates its
    /// arrays: the in-turn check calls <see cref="OverEach"/> with its own. Fork only.
    /// </summary>
    public static double Over(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach)
    {
        var over = new double[PointsAcross(reach)];
        OverEach(outer, toolCentre, toolHeading, reach, over);
        double worst = 0;
        foreach (double o in over) worst = Math.Max(worst, o); // a NaN stays NaN
        return worst;
    }

    /// <summary>
    /// How many points across the implement <see cref="OverEach"/> looks at for that reach: one every
    /// <see cref="ObstacleStep"/>, both ends included; 2 (both at the centre) for a reach that is no number, not
    /// above 0 or wider than any implement (<see cref="MostReach"/>, which <see cref="OverEach"/> fills with NaN).
    /// Fork only.
    /// </summary>
    public static int PointsAcross(double reach)
        => Math.Max(1, (int)Math.Ceiling(2 * ReachOf(reach) / ObstacleStep)) + 1;

    /// <summary>Room for <see cref="OverEach"/>'s work, so a caller that looks every cycle allocates nothing: the
    /// distance from a block's middle to each edge of the fence and the edges near enough to be a point's nearest.
    /// Grown when a fence has more edges than it holds, never past <see cref="MostScratchEdges"/>. One caller's: not
    /// shared between threads. Fork only.</summary>
    public sealed class OverScratch
    {
        internal double[] ToMiddle = Array.Empty<double>();
        internal int[] Near = Array.Empty<int>();

        internal void Hold(int edges)
        {
            if (ToMiddle.Length < edges)
            {
                // Both made before either is kept: one that can't be made leaves the room as it was, never one array
                // longer than the other (Sourcery on fork #686).
                var toMiddle = new double[edges];
                var near = new int[edges];
                ToMiddle = toMiddle;
                Near = near;
            }
        }
    }

    /// <summary>Points of the implement measured together against the fence's edges (<see cref="OverEach"/>):
    /// 32 points are 7.75 m of it.</summary>
    internal const int BlockPoints = 32;

    /// <summary>How many edges of a fence <see cref="OverEach"/> measured a point's distance against, on this thread
    /// (the inside tests' edges are not counted here): the tests hold it to the work the blocks save (thread-static, as
    /// the hot path's counters). Fork only.</summary>
    [ThreadStatic] internal static long EdgesMeasured;

    /// <summary>The most edges one <see cref="OverEach"/> walks, its points' inside tests (each the edges of its strip,
    /// <see cref="FenceOutline.InsideEdges"/>), its blocks' walks of the outline and its points' near edges together:
    /// past it the points not yet tested or measured are NaN, which the in-turn check says as a place it can't read,
    /// and AutoSteer goes off. The widest implement the settings take across a fence of 2 000
    /// corners measures under a quarter of it, an 8 m implement across a fence of 20 000 corners well under a
    /// hundredth; a boundary of hundreds of thousands of corners would hold up the GPS cycle (Sourcery on fork #686).
    /// Fork only.</summary>
    internal const long MostEdgesPerLook = 4_000_000;

    /// <summary>The most fence edges <see cref="OverScratch"/> holds room for (12 bytes an edge: under 800 KB). A
    /// fence of more corners is measured without it, each point outside against the whole outline, the same distance
    /// to the last bit, under the same <see cref="MostEdgesPerLook"/>: room in proportion to a fence of millions of
    /// corners was made on the GPS cycle's thread and kept for the next look (Sourcery on fork #686). A field's fence
    /// has a few thousand corners at most. Fork only.</summary>
    internal const int MostScratchEdges = 65_536;

    /// <summary>
    /// How far each point of the implement is outside <paramref name="outline"/> (a copy of the hard fence's outline,
    /// <see cref="FenceOutline"/>: the edges and the inside test of one outline), from its left end (index 0)
    /// to its right end, the points as <see cref="Over"/> looks at them: 0 inside, NaN for a place or a heading
    /// that is no number, and every point NaN for a reach wider than any implement (<see cref="MostReach"/>). Fills
    /// the first <see cref="PointsAcross"/> entries of <paramref name="over"/>, which must hold that many. The same
    /// point of the implement has the same index from one cycle to the next while the reach stays the same, so the
    /// in-turn fence check (<see cref="FenceInTurnWatch"/>) holds each point to where it was when the turn started.
    /// <para>Each distance is the one <see cref="OutsideBy"/> gives, to the last bit, but the fence's outline is not
    /// walked for every point outside (at the widest implement, 12 801 walks of a detailed fence in one GPS cycle:
    /// Sourcery on fork #686). The points go in blocks of <see cref="BlockPoints"/>; for a block with a point outside,
    /// the outline is walked once from the block's middle, and a point is measured only against the edges within the
    /// nearest edge's distance from the middle plus the block's whole length. That holds every point's nearest edge: a
    /// point is no further than half the block from the middle, so its nearest edge is no further from it than the
    /// middle's nearest plus half the block, and no further from the middle than that plus half the block again.
    /// <paramref name="scratch"/> is the room for it (allocated here when none is given); a fence of more corners than
    /// <see cref="MostScratchEdges"/> is measured without it, each point outside against the whole outline. No more than
    /// <see cref="MostEdgesPerLook"/> edges are walked, the inside tests' (<see cref="FenceOutline.InsideEdges"/>) and the
    /// distances' together: the points not tested inside then, and the points outside not measured, are NaN. A place or a heading
    /// that is no number is NaN at every point whatever the fence, one of under 3 corners too (Sourcery on fork #686:
    /// such a fence gave 0, read as inside). Fork only.</para>
    /// </summary>
    public static void OverEach(FenceOutline outline, Vec3 toolCentre, double toolHeading, double reach, Span<double> over,
        OverScratch? scratch = null)
        => OverEach(outline, toolCentre, toolHeading, reach, over, scratch, MostEdgesPerLook);

    /// <summary><see cref="OverEach(FenceOutline, Vec3, double, double, Span{double}, OverScratch?)"/> on a copy of
    /// <paramref name="outer"/>'s outline taken now (<see cref="FenceOutline.Copy"/>, allocated here): every point NaN
    /// when it is too big to copy, held to the same most corners and strip entries as the in-turn check's copy
    /// (<see cref="FenceOutline.MostCorners"/>, <see cref="FenceOutline.MostStripEntries"/>): nothing is copied or built
    /// for a bigger one (Sourcery on fork #686: copied whatever its size). Fork only.</summary>
    public static void OverEach(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach, Span<double> over,
        OverScratch? scratch = null)
        => OverEach(outer, toolCentre, toolHeading, reach, over, scratch, MostEdgesPerLook);

    /// <summary><see cref="OverEach(BoundaryPolygon, Vec3, double, double, Span{double}, OverScratch?)"/> with the most
    /// edges one look measures, and the most edges its room holds, given (the tests give small ones). Fork only.</summary>
    internal static void OverEach(BoundaryPolygon outer, Vec3 toolCentre, double toolHeading, double reach, Span<double> over,
        OverScratch? scratch, long mostEdges, int mostScratchEdges = MostScratchEdges)
    {
        var outline = FenceOutline.Copy(outer.Points);
        if (outline is null)
        {
            int points = PointsAcross(reach);
            if (over.Length < points) throw new ArgumentException($"room for {points} points needed", nameof(over));
            over[..points].Fill(double.NaN);
            return;
        }
        OverEach(outline, toolCentre, toolHeading, reach, over, scratch, mostEdges, mostScratchEdges);
    }

    /// <summary><see cref="OverEach(FenceOutline, Vec3, double, double, Span{double}, OverScratch?)"/> with the most
    /// edges one look measures, and the most edges its room holds, given: the tests give small ones, so a fence of more
    /// corners than that needs no millions of them. Fork only.</summary>
    internal static void OverEach(FenceOutline outline, Vec3 toolCentre, double toolHeading, double reach, Span<double> over,
        OverScratch? scratch, long mostEdges, int mostScratchEdges = MostScratchEdges)
    {
        int points = PointsAcross(reach);
        if (over.Length < points) throw new ArgumentException($"room for {points} points needed", nameof(over));
        var each = over[..points];
        if (reach > MostReach)
        {
            each.Fill(double.NaN);
            return;
        }
        if (!double.IsFinite(toolCentre.Easting) || !double.IsFinite(toolCentre.Northing) || !double.IsFinite(toolHeading))
        {
            each.Fill(double.NaN);
            return;
        }
        // The edges and the inside test are the copy's: one outline, whatever the fence is now.
        var pts = outline.Corners;
        if (pts.Length < 3)
        {
            each.Clear();
            return;
        }

        reach = ReachOf(reach);
        double rightE = Math.Cos(toolHeading), rightN = -Math.Sin(toolHeading);
        bool anyOutside = false;
        // The edges walked so far, the inside tests' and the distances' together, held to mostEdges: one inside test
        // walks every edge of its strip, and a fence that runs back and forth within one strip puts them all in it, so
        // the widest implement's 12 801 points could walk 65 536 edges each (Sourcery on fork #686). The points not
        // tested by then are NaN.
        long measured = 0;
        for (int i = 0; i < points; i++)
        {
            var (e, n) = PointAt(toolCentre, rightE, rightN, reach, i, points);
            if (!double.IsFinite(e) || !double.IsFinite(n))
            {
                each[i] = double.NaN;
                continue;
            }
            int insideEdges = outline.InsideEdges(e, n);
            if (measured + insideEdges > mostEdges)
            {
                each[i..].Fill(double.NaN);
                break;
            }
            measured += insideEdges;
            if (outline.IsInside(e, n)) each[i] = 0;
            else
            {
                each[i] = -1; // outside: measured below
                anyOutside = true;
            }
        }
        if (!anyOutside) return;
        // A fence of more corners than one look still measures is not walked at all, nor its room made: one walk of it
        // from the first block's middle is already past the limit. Each point outside is NaN, a point inside stays 0
        // (the inside test reads the copy's index, built once with it; Sourcery on fork #686).
        if (measured + pts.Length > mostEdges)
        {
            NotMeasured(each, 0);
            return;
        }

        if (pts.Length > mostScratchEdges)
        {
            WithoutRoom(pts, toolCentre, rightE, rightN, reach, each, mostEdges, measured);
            return;
        }

        scratch ??= new OverScratch();
        scratch.Hold(pts.Length);
        var toMiddle = scratch.ToMiddle;
        var near = scratch.Near;
        for (int first = 0; first < points; first += BlockPoints)
        {
            int last = Math.Min(first + BlockPoints, points) - 1;
            bool blockOutside = false;
            for (int i = first; i <= last && !blockOutside; i++) blockOutside = each[i] < 0;
            if (!blockOutside) continue;
            if (measured + pts.Length > mostEdges)
            {
                NotMeasured(each, first);
                return;
            }

            var (fe, fn) = PointAt(toolCentre, rightE, rightN, reach, first, points);
            var (le, ln) = PointAt(toolCentre, rightE, rightN, reach, last, points);
            double me = (fe + le) / 2, mn = (fn + ln) / 2;
            double half = Math.Sqrt((le - fe) * (le - fe) + (ln - fn) * (ln - fn)) / 2;

            // The outline once from the block's middle.
            double nearest2 = double.MaxValue;
            for (int k = 0, j = pts.Length - 1; k < pts.Length; j = k++)
            {
                double d2 = ToEdge2(pts[j], pts[k], me, mn);
                toMiddle[k] = d2;
                nearest2 = Math.Min(nearest2, d2); // a NaN stays NaN, as in ToOutline
            }
            measured += pts.Length;
            EdgesMeasured += pts.Length;
            if (double.IsNaN(nearest2))
            {
                for (int i = first; i <= last; i++) if (each[i] < 0) each[i] = double.NaN;
                continue;
            }

            // The edges that can be a point's nearest, with room for the rounding of the points' places.
            double limit = (Math.Sqrt(nearest2) + 2 * half) * (1 + 1e-9) + 1e-6;
            double limit2 = limit * limit;
            int nearCount = 0;
            for (int k = 0; k < pts.Length; k++)
                if (!(toMiddle[k] > limit2)) near[nearCount++] = k;

            for (int i = first; i <= last; i++)
            {
                if (!(each[i] < 0)) continue;
                if (measured + nearCount > mostEdges)
                {
                    NotMeasured(each, i);
                    return;
                }
                var (e, n) = PointAt(toolCentre, rightE, rightN, reach, i, points);
                double best = double.MaxValue;
                for (int c = 0; c < nearCount; c++)
                {
                    int k = near[c];
                    best = Math.Min(best, ToEdge2(pts[k == 0 ? pts.Length - 1 : k - 1], pts[k], e, n));
                }
                measured += nearCount;
                EdgesMeasured += nearCount;
                each[i] = Math.Sqrt(best);
            }
        }
    }

    /// <summary>A fence of more corners than <see cref="MostScratchEdges"/>: each point outside measured against the
    /// whole outline, as <see cref="OutsideBy"/> measures it, with no room made for the corners; past
    /// <paramref name="mostEdges"/>, <paramref name="measured"/> of them walked already, the points outside left are
    /// NaN.</summary>
    private static void WithoutRoom(BoundaryPoint[] pts, Vec3 toolCentre, double rightE, double rightN, double reach,
        Span<double> each, long mostEdges, long measured)
    {
        int points = each.Length;
        for (int i = 0; i < points; i++)
        {
            if (!(each[i] < 0)) continue;
            if (measured + pts.Length > mostEdges)
            {
                NotMeasured(each, i);
                return;
            }
            var (e, n) = PointAt(toolCentre, rightE, rightN, reach, i, points);
            double best = double.MaxValue;
            for (int k = 0, j = pts.Length - 1; k < pts.Length; j = k++)
                best = Math.Min(best, ToEdge2(pts[j], pts[k], e, n)); // a NaN stays NaN, as in ToOutline
            measured += pts.Length;
            EdgesMeasured += pts.Length;
            each[i] = Math.Sqrt(best);
        }
    }

    /// <summary>The points outside from <paramref name="from"/> on, not measured: NaN.</summary>
    private static void NotMeasured(Span<double> each, int from)
    {
        for (int i = from; i < each.Length; i++)
            if (each[i] < 0) each[i] = double.NaN;
    }

    private static double ReachOf(double reach) => reach > 0 && reach <= MostReach ? reach : 0;

    /// <summary>Point <paramref name="i"/> of <paramref name="points"/> across the implement, from its left end.</summary>
    private static (double E, double N) PointAt(Vec3 toolCentre, double rightE, double rightN, double reach, int i, int points)
    {
        double across = -reach + 2 * reach * i / (points - 1);
        return (toolCentre.Easting + across * rightE, toolCentre.Northing + across * rightN);
    }

    /// <summary>
    /// A trailed or TBT implement, for the look-ahead to pull along the curve: its <see cref="Geometry"/>
    /// (<see cref="RigGeometry.Geometry"/>) and, for a TBT tool, the tank's heading now (radians). The
    /// implement's own heading is the one the look-ahead is given. Its working centre follows the hitch as
    /// the tool position has it (Torriem's: the tool's wheels pulled toward the hitch, the drawbar held to
    /// <see cref="ToolGeometry.MaxAngle"/>), so round a bend it cuts in. Turned with the tractor, as a
    /// rear implement is, a trailed drill 5.9 m behind the rear axle was 1.3 to 2.8 m outside where it goes
    /// on a 6 m bend over 2 s of travel at 4 to 12 km/h, and an obstacle on the inside of the bend was seen
    /// late or not at all (Sourcery on fork #291).
    /// <see cref="SlideRad"/> is how far the implement's own GPS finds it turned about its pin from where the tool
    /// position has it (0 with no trusted fix, and for a TBT tool). Pulled from there as the tool position pulls it, it
    /// comes back in line within the look-ahead, and on a slope it does not: a drill 10° slid towards the fence went
    /// 1.3 m over it with AutoSteer on. The guards look both ways, with the slide coming out and with it
    /// held, and take the worse. Fork only.
    /// </summary>
    public readonly record struct Trail(ToolGeometry Geometry, double TankHeading = 0, double SlideRad = 0)
    {
        /// <summary>Whether there is a slide to hold: a trailed implement's, a finite number that is not 0.</summary>
        internal bool Slides => Geometry.Mount == ToolMount.Trailing && SlideRad != 0 && double.IsFinite(SlideRad);
    }

    /// <summary>
    /// How the tractor steers over the look-ahead: one curvature all along it (<see cref="Constant"/>), or its wheels
    /// turning from where they are now towards the angle the line asks, no faster than the steering turns them
    /// (<see cref="Towards"/>). The look-ahead went along the angle asked, as if the wheels were there at once: on the
    /// beta robot (Eucaliptal, simulator, the night of 21 Dec 2026) AutoSteer was engaged 45° off a line near a hard
    /// fence with wheels turning 15°/s, the tractor sped up to 15.5 km/h with its wheels still turned towards the
    /// line and ran 56° past it, and while the line asked left the wheels were still right: the look-ahead turned the
    /// 8 m front boom back left, and its end went 1.4 m over the fence with AutoSteer on. Fork only.
    /// </summary>
    public readonly struct Steering
    {
        private readonly double _now, _asked, _perMetre, _wheelbase, _curvature;

        /// <summary>Whether the curvature is the same all along the look-ahead.</summary>
        public bool IsConstant { get; }

        /// <summary>How far on (metres) the wheels are at the angle asked; 0 for a constant curvature.</summary>
        public double SettledAfter { get; }

        private Steering(double curvature)
        {
            IsConstant = true;
            _curvature = curvature;
            _now = _asked = _perMetre = _wheelbase = SettledAfter = 0;
        }

        private Steering(double nowDeg, double askedDeg, double degPerMetre, double wheelbase)
        {
            IsConstant = false;
            _now = nowDeg; _asked = askedDeg; _perMetre = degPerMetre; _wheelbase = wheelbase;
            _curvature = 0;
            SettledAfter = Math.Abs(askedDeg - nowDeg) / degPerMetre;
        }

        /// <summary>One curvature (1/m, + = to the right) all along the look-ahead.</summary>
        public static Steering Constant(double curvature) => new(curvature);

        /// <summary>
        /// The wheels at <paramref name="nowDeg"/> now, turning towards <paramref name="askedDeg"/> by at most
        /// <paramref name="degPerMetre"/> for each metre driven (the steering's wheel speed over the tractor's speed),
        /// each angle held within the lock as <see cref="Curvature"/> holds it (+ = right). The angle asked alone (a
        /// constant curvature, as before) for wheels where they are not known (<paramref name="nowDeg"/> no number)
        /// or that turn at once (a rate that is no number or infinite); the angle they are at for wheels that do not
        /// turn (a rate of 0 or less). An angle asked that is no number is straight, as <see cref="Curvature"/> reads
        /// it, and without a wheelbase it is straight all along.
        /// </summary>
        public static Steering Towards(double nowDeg, double askedDeg, double degPerMetre, double wheelbase, double maxSteerAngleDeg)
        {
            if (!(wheelbase > 0)) return Constant(0);
            double max = MaxAngle(maxSteerAngleDeg);
            double asked = double.IsFinite(askedDeg) ? Math.Clamp(askedDeg, -max, max) : 0;
            if (!double.IsFinite(nowDeg) || double.IsNaN(degPerMetre) || double.IsPositiveInfinity(degPerMetre))
                return Constant(Curvature(asked, wheelbase, maxSteerAngleDeg));
            double now = Math.Clamp(nowDeg, -max, max);
            if (!(degPerMetre > 0)) return Constant(Curvature(now, wheelbase, maxSteerAngleDeg));
            if (now == asked) return Constant(Curvature(asked, wheelbase, maxSteerAngleDeg));
            return new Steering(now, asked, degPerMetre, wheelbase);
        }

        /// <summary>The curvature (1/m, + = to the right) <paramref name="d"/> metres on along the look-ahead.</summary>
        public double CurvatureAt(double d)
        {
            if (IsConstant) return _curvature;
            double most = _perMetre * Math.Max(d, 0);
            double angle = _now + Math.Clamp(_asked - _now, -most, most);
            return Math.Tan(angle * Math.PI / 180) / _wheelbase;
        }
    }

    /// <summary>The trailed implement is pulled this far at a time along the look-ahead.</summary>
    private const double TrailStep = 0.1;

    /// <summary>With the wheels turning over the look-ahead, the pivot is driven on this far at a time.</summary>
    private const double PivotStep = 0.1;

    /// <summary>The most steps the pivot is driven in at one call of the sweep (<see cref="PivotStep"/>).</summary>
    private const int MostPivotSteps = 2000;

    /// <summary>Where the implement is as the tractor drives the look-ahead: along the tool's heading going
    /// straight, else turned with the tractor about its turning centre, or for a trailed implement pulled
    /// along behind its hitch. Distances only go forward (<see cref="To"/>).</summary>
    private ref struct RigSweep
    {
        private readonly bool _straight, _trailed, _varying;
        private readonly double _curvature, _ce, _cn;
        private readonly Vec3 _pivot;
        private readonly double _e0, _n0, _h0;
        private readonly ToolGeometry _g;
        private readonly double _along, _across; // the given centre from the model's, in the tool's frame
        private readonly double _slide; // held through the look-ahead (Trail.SlideRad), 0 when it comes out
        private double _pulled; // a trailed implement's heading as it is pulled, without the slide held
        private double _d, _toolPivotE, _toolPivotN, _tankE, _tankN, _tankH;
        // With the wheels turning (Steering not constant): the pivot driven on step by step, and a front or rear
        // implement's centre and heading from the pivot's, in the pivot's frame.
        private readonly Steering _steering;
        private readonly double _rigidAlong, _rigidAcross, _rigidTurn;
        private double _pd, _pe, _pn, _ph;

        /// <summary>The implement's centre (as given, moved with it) and heading at the distance reached.</summary>
        public double CentreE, CentreN, Heading;

        /// <summary>Right of the implement's heading: (cos h, -sin h).</summary>
        public double RightE => Math.Cos(Heading);
        public double RightN => -Math.Sin(Heading);

        public RigSweep(Vec3 toolCentre, double toolHeading, Vec3 pivot, in Steering steering, Trail? trail, bool holdSlide = false)
        {
            _steering = steering;
            _varying = !steering.IsConstant;
            double curvature = _varying ? 0 : steering.CurvatureAt(0);
            _straight = !_varying && (!double.IsFinite(curvature) || Math.Abs(curvature) < Straight);
            _curvature = _straight || _varying ? 0 : curvature;
            _pivot = pivot;
            _pd = 0; _pe = pivot.Easting; _pn = pivot.Northing; _ph = pivot.Heading;
            double fromPivotE = toolCentre.Easting - pivot.Easting, fromPivotN = toolCentre.Northing - pivot.Northing;
            _rigidAlong = fromPivotE * Math.Sin(pivot.Heading) + fromPivotN * Math.Cos(pivot.Heading);
            _rigidAcross = fromPivotE * Math.Cos(pivot.Heading) - fromPivotN * Math.Sin(pivot.Heading);
            _rigidTurn = toolHeading - pivot.Heading;
            // The turning centre, on the pivot's right for a right turn (curvature > 0), its left for a left one.
            double radius = _straight ? 0 : 1 / curvature;
            _ce = pivot.Easting + radius * Math.Cos(pivot.Heading);
            _cn = pivot.Northing - radius * Math.Sin(pivot.Heading);
            _e0 = toolCentre.Easting; _n0 = toolCentre.Northing; _h0 = toolHeading;
            CentreE = _e0; CentreN = _n0; Heading = _h0;
            _d = 0;
            _g = trail?.Geometry ?? default;
            _trailed = trail.HasValue && _g.Mount is ToolMount.Trailing or ToolMount.TBT;
            _slide = holdSlide && trail is { Slides: true } ? trail.Value.SlideRad : 0;
            _pulled = _h0;
            _along = _across = _toolPivotE = _toolPivotN = _tankE = _tankN = _tankH = 0;
            if (!_trailed) return;
            // The rig now, from the pivot and the headings: the tool's wheels and its centre behind the hitch
            // (behind the tank for a TBT tool) along the tool's heading.
            var (hitchE, hitchN) = Hitch(pivot.Easting, pivot.Northing, pivot.Heading);
            if (_slide != 0)
            {
                // The implement without its slide is what the tool position pulls; the slide is put back at each place.
                (_e0, _n0) = About(_e0, _n0, hitchE, hitchN, -_slide);
                _pulled = _h0 -= _slide;
            }
            double fromE = hitchE, fromN = hitchN;
            if (_g.Mount == ToolMount.TBT)
            {
                _tankH = trail!.Value.TankHeading;
                _tankE = hitchE - Math.Sin(_tankH) * _g.TankTrailingHitchLength;
                _tankN = hitchN - Math.Cos(_tankH) * _g.TankTrailingHitchLength;
                fromE = _tankE; fromN = _tankN;
            }
            _toolPivotE = fromE - Math.Sin(_h0) * _g.TrailingHitchLength;
            _toolPivotN = fromN - Math.Cos(_h0) * _g.TrailingHitchLength;
            double behind = _g.TrailingHitchLength + _g.TrailingToolToPivotLength;
            double dE = _e0 - (fromE - Math.Sin(_h0) * behind), dN = _n0 - (fromN - Math.Cos(_h0) * behind);
            _along = dE * Math.Sin(_h0) + dN * Math.Cos(_h0);
            _across = dE * Math.Cos(_h0) - dN * Math.Sin(_h0);
        }

        /// <summary>The pivot <paramref name="d"/> metres on along the curve: its place and heading. With the wheels
        /// turning, driven on to there (never back).</summary>
        private (double E, double N, double H) PivotAt(double d)
        {
            if (_varying) { DrivePivot(d); return (_pe, _pn, _ph); }
            if (_straight)
                return (_pivot.Easting + Math.Sin(_pivot.Heading) * d, _pivot.Northing + Math.Cos(_pivot.Heading) * d, _pivot.Heading);
            var (e, n) = Turned(_pivot.Easting, _pivot.Northing, d * _curvature);
            return (e, n, _pivot.Heading + d * _curvature);
        }

        /// <summary>
        /// The pivot driven on to <paramref name="d"/> metres along the look-ahead with the wheels turning: in steps of
        /// <see cref="PivotStep"/> at most, each an arc of the curvature at its middle, and once the wheels are at the
        /// angle asked the rest in one arc. No more than <see cref="MostPivotSteps"/> steps a call: a look-ahead that
        /// long (a speed read wrong) is driven in longer steps. A distance that is no number drives nothing.
        /// </summary>
        private void DrivePivot(double d)
        {
            if (!double.IsFinite(d) || !(d > _pd)) return;
            double turning = Math.Min(d, _steering.SettledAfter);
            if (turning > _pd)
            {
                int steps = (int)Math.Min(Math.Ceiling((turning - _pd) / PivotStep), MostPivotSteps);
                double from = _pd, ds = (turning - from) / steps;
                for (int i = 0; i < steps; i++)
                {
                    double at = from + i * ds;
                    Arc(_steering.CurvatureAt(at + ds / 2), ds);
                }
                _pd = turning;
            }
            if (d > _pd) { Arc(_steering.CurvatureAt(d), d - _pd); _pd = d; }
        }

        /// <summary>The pivot on <paramref name="ds"/> metres along an arc of <paramref name="k"/> (1/m, + = right).</summary>
        private void Arc(double k, double ds)
        {
            if (!double.IsFinite(k) || Math.Abs(k) < Straight)
            {
                _pe += Math.Sin(_ph) * ds;
                _pn += Math.Cos(_ph) * ds;
                return;
            }
            double h1 = _ph + k * ds;
            _pe += (Math.Cos(_ph) - Math.Cos(h1)) / k;
            _pn += (Math.Sin(h1) - Math.Sin(_ph)) / k;
            _ph = h1;
        }

        /// <summary>A point turned clockwise (a right turn) by <paramref name="a"/> radians about the turning centre.</summary>
        private readonly (double E, double N) Turned(double e, double n, double a)
        {
            double c = Math.Cos(a), s = Math.Sin(a), de = e - _ce, dn = n - _cn;
            return (_ce + de * c + dn * s, _cn - de * s + dn * c);
        }

        private readonly (double E, double N) Hitch(double e, double n, double h) =>
            (e + Math.Sin(h) * _g.AttachX, n + Math.Cos(h) * _g.AttachX);

        /// <summary>On to <paramref name="d"/> metres along the look-ahead (never back).</summary>
        public void To(double d)
        {
            if (!(d > _d)) return;
            if (!_trailed)
            {
                _d = d;
                if (_varying)
                {
                    var (pe, pn, ph) = PivotAt(d);
                    double sinP = Math.Sin(ph), cosP = Math.Cos(ph);
                    CentreE = pe + _rigidAlong * sinP + _rigidAcross * cosP;
                    CentreN = pn + _rigidAlong * cosP - _rigidAcross * sinP;
                    Heading = ph + _rigidTurn;
                    return;
                }
                if (_straight) { CentreE = _e0 + Math.Sin(_h0) * d; CentreN = _n0 + Math.Cos(_h0) * d; return; }
                (CentreE, CentreN) = Turned(_e0, _n0, d * _curvature);
                Heading = _h0 + d * _curvature;
                return;
            }
            while (_d < d)
            {
                _d = Math.Min(d, _d + TrailStep);
                var (pe, pn, ph) = PivotAt(_d);
                var (hitchE, hitchN) = Hitch(pe, pn, ph);
                double fromE = hitchE, fromN = hitchN;
                if (_g.Mount == ToolMount.TBT)
                {
                    _tankH = RigGeometry.HoldTrailedAngle(Toward(_tankE, _tankN, hitchE, hitchN, _tankH), ph, _g.MaxAngle);
                    _tankE = hitchE - Math.Sin(_tankH) * _g.TankTrailingHitchLength;
                    _tankN = hitchN - Math.Cos(_tankH) * _g.TankTrailingHitchLength;
                    fromE = _tankE; fromN = _tankN;
                    _pulled = Toward(_toolPivotE, _toolPivotN, fromE, fromN, _pulled);
                }
                else _pulled = RigGeometry.HoldTrailedAngle(Toward(_toolPivotE, _toolPivotN, fromE, fromN, _pulled), ph, _g.MaxAngle);
                double sinH = Math.Sin(_pulled), cosH = Math.Cos(_pulled);
                _toolPivotE = fromE - sinH * _g.TrailingHitchLength;
                _toolPivotN = fromN - cosH * _g.TrailingHitchLength;
                double behind = _g.TrailingHitchLength + _g.TrailingToolToPivotLength;
                CentreE = fromE - sinH * behind + _along * sinH + _across * cosH;
                CentreN = fromN - cosH * behind + _along * cosH - _across * sinH;
                Heading = _pulled + _slide;
                if (_slide != 0) (CentreE, CentreN) = About(CentreE, CentreN, hitchE, hitchN, _slide);
            }
        }

        /// <summary>The point (<paramref name="e"/>, <paramref name="n"/>) turned clockwise by <paramref name="a"/>
        /// radians about (<paramref name="aboutE"/>, <paramref name="aboutN"/>).</summary>
        private static (double E, double N) About(double e, double n, double aboutE, double aboutN, double a)
        {
            double c = Math.Cos(a), s = Math.Sin(a), de = e - aboutE, dn = n - aboutN;
            return (aboutE + de * c + dn * s, aboutN - de * s + dn * c);
        }

        /// <summary>The heading from a trailed point to what pulls it; <paramref name="fallback"/> when they meet.</summary>
        private static double Toward(double fromE, double fromN, double toE, double toN, double fallback)
        {
            double dx = toE - fromE, dy = toN - fromN;
            return Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9 ? fallback : Math.Atan2(dx, dy);
        }
    }

    /// <summary>A polygon's bounding box, for the points of the implement nowhere near it.</summary>
    private readonly struct Box
    {
        private readonly double _minE, _maxE, _minN, _maxN;
        private Box(double minE, double maxE, double minN, double maxN) { _minE = minE; _maxE = maxE; _minN = minN; _maxN = maxN; }

        public static Box Of(BoundaryPolygon polygon)
        {
            double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
            foreach (var p in polygon.Points)
            {
                minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
                minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
            }
            return new Box(minE, maxE, minN, maxN);
        }

        /// <summary>Could a point within <paramref name="reach"/> of (e, n) be in the box?</summary>
        public bool Near(double e, double n, double reach) =>
            e >= _minE - reach && e <= _maxE + reach && n >= _minN - reach && n <= _maxN + reach;
    }

    /// <summary>
    /// The curvature (1/m, + = to the right) of a tractor steering <paramref name="steerAngleDeg"/>
    /// (+ = right) with <paramref name="wheelbase"/>, the angle held within <paramref name="maxSteerAngleDeg"/>.
    /// 0 without a wheelbase.
    /// </summary>
    public static double Curvature(double steerAngleDeg, double wheelbase, double maxSteerAngleDeg)
    {
        if (!(wheelbase > 0) || !double.IsFinite(steerAngleDeg)) return 0;
        double max = MaxAngle(maxSteerAngleDeg);
        return Math.Tan(Math.Clamp(steerAngleDeg, -max, max) * Math.PI / 180) / wheelbase;
    }

    /// <summary>The lock <see cref="Curvature"/> holds an angle to: Max Steer Angle, 45° when not above 0, within 1 to 60°.</summary>
    private static double MaxAngle(double maxSteerAngleDeg) => Math.Clamp(maxSteerAngleDeg > 0 ? maxSteerAngleDeg : 45, 1, 60);

    /// <summary>Metres outside the polygon, 0 inside.</summary>
    internal static double OutsideBy(BoundaryPolygon outer, double e, double n)
        => outer.IsPointInside(e, n) ? 0 : ToOutline(outer, e, n);

    /// <summary>Metres inside the polygon, 0 outside.</summary>
    internal static double InsideBy(BoundaryPolygon polygon, double e, double n)
        => polygon.IsPointInside(e, n) ? ToOutline(polygon, e, n) : 0;

    private static double ToOutline(BoundaryPolygon polygon, double e, double n)
    {
        var pts = polygon.Points;
        double best = double.MaxValue;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
            best = Math.Min(best, ToEdge2(pts[j], pts[i], e, n));
        return Math.Sqrt(best);
    }

    /// <summary>The square of the distance from (e, n) to the edge from <paramref name="a"/> to <paramref name="b"/>:
    /// one formula for <see cref="ToOutline"/> and <see cref="OverEach"/>, so both give the same distance to the bit.</summary>
    private static double ToEdge2(BoundaryPoint a, BoundaryPoint b, double e, double n)
    {
        double ax = a.Easting, ay = a.Northing;
        double dx = b.Easting - ax, dy = b.Northing - ay;
        double len2 = dx * dx + dy * dy;
        double t = len2 > 0 ? Math.Clamp(((e - ax) * dx + (n - ay) * dy) / len2, 0, 1) : 0;
        double px = ax + t * dx - e, py = ay + t * dy - n;
        return px * px + py * py;
    }
}
