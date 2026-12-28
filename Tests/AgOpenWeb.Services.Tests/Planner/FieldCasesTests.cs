// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.YouTurn.Planner;

namespace AgOpenWeb.Services.Tests.Planner;

/// <summary>
/// The cases of issue #1031 (<see cref="FieldCases"/>), each in two parts: what the steps built so
/// far (the pass table, the judge, the app's own implement kinematics) already show of it, which
/// runs now; and what the planner must do there, which waits on the step named.
/// </summary>
[TestFixture]
public class FieldCasesTests
{
    private const string NoPlanner = "Waits on steps 1.5 to 1.7 (FieldCases.Planner)";

    // ── #1017: no landing in a pocket ───────────────────────────────────────────────────────────

    [Test]
    public void Pocket_the_table_refuses_a_pocket_shorter_than_the_landing_room()
    {
        // The tip of the bay 20 m from the north fence: what is left of pass -1 beyond it is 14 m.
        var north = FieldCases.Table(FieldCases.Pocket(tipNorthing: 130)).Stretches(-1)[^1];
        Assert.That(north.Length, Is.LessThan(TurnSettings.DefaultLandingRoom));
        Assert.That(north.High.CanLand, Is.False);
        Assert.That(north.High.WhyNot!.Reason, Is.EqualTo(RefusalReason.NoRoomToLand));
    }

    [Test]
    public void Pocket_of_1017_the_table_lets_a_turn_land_and_the_judge_measures_the_room_from_the_landing()
    {
        // #1017's field: 44 m of pass -1 lie beyond the tip, so the table lets a turn land there...
        var inputs = FieldCases.Pocket(tipNorthing: 100);
        var north = FieldCases.Table(inputs).Stretches(-1)[^1];
        Assert.That(north.Length, Is.EqualTo(44.4).Within(0.5));
        Assert.That(north.High.CanLand, Is.True);

        // ...but a turn that joins pass -1 at y 120, as the present method's did within a few metres, has
        // 18 m ahead before the tractor comes within the U-turn distance of the tip, and the judge says
        // so. With the tip 10 m further south the same turn has room (#1017's two tests).
        var tight = new TurnJudge(inputs).Judge(new JudgedTurn(Bulb(joinNorthing: 120), 0, Along.WithTrack, -1, Along.AgainstTrack));
        Assert.That(tight.LandRoom, Is.EqualTo(18).Within(1));
        Assert.That(tight.Breaches.Select(b => b.Rule), Has.Member("LANDS-WITHOUT-ROOM"));
        var roomy = new TurnJudge(FieldCases.Pocket(tipNorthing: 90)).Judge(new JudgedTurn(Bulb(joinNorthing: 120), 0, Along.WithTrack, -1, Along.AgainstTrack));
        Assert.That(roomy.LandRoom, Is.EqualTo(28).Within(1));
        Assert.That(roomy.Breaches.Select(b => b.Rule), Has.No.Member("LANDS-WITHOUT-ROOM"));
    }

    [Test, Ignore(NoPlanner)]
    public void Pocket_of_1017_a_turn_onto_pass_minus_1_lands_with_the_room_ahead_or_is_refused()
    {
        var inputs = FieldCases.Pocket(tipNorthing: 100);
        var planner = FieldCases.Planner(inputs);
        var from = planner.Stretches(0)[^1];
        var to = planner.Stretches(-1)[^1];
        var answer = planner.Turn(TurnAsk.From(planner, planner.PointOn(0, from.To - 30, Along.WithTrack), from.Id, Along.WithTrack, to.Id, Along.AgainstTrack));
        if (answer.Path == null) Assert.Pass($"refused: {answer.Refusal?.Sentence()}");
        var verdict = new TurnJudge(inputs).Judge(new JudgedTurn(answer.Path!, 0, Along.WithTrack, -1, Along.AgainstTrack));
        Assert.That(verdict.LandRoom, Is.GreaterThanOrEqualTo(TurnSettings.DefaultLandingRoom - 0.5), verdict.ToString());
    }

    /// <summary>A turn from pass 0 going north onto pass -1 going south (3 m apart, radius 6 m), after
    /// 10 m on pass 0: right, round to the left, right again, joining pass -1 at
    /// <paramref name="joinNorthing"/>.</summary>
    private static List<Vec3> Bulb(double joinNorthing)
    {
        const double r = 6, step = 0.25;
        List<Vec3> Walk(double a)
        {
            double e = 1.5, n = 0, h = 0;
            var pts = new List<Vec3> { new(e, n, h) };
            void Go(double length, double curve)
            {
                for (double d = 0; d < length - 1e-9; d += step)
                {
                    double l = Math.Min(step, length - d);
                    h += curve * l;
                    e += Math.Sin(h) * l;
                    n += Math.Cos(h) * l;
                    pts.Add(new Vec3(e, n, h));
                }
            }
            Go(10, 0);
            Go(r * a, 1 / r);
            Go(r * (Math.PI + 2 * a), -1 / r);
            Go(r * a, 1 / r);
            return pts;
        }
        double lo = 0, hi = Math.PI / 2;
        for (int i = 0; i < 50; i++)
        {
            double mid = (lo + hi) / 2;
            if (Walk(mid)[^1].Easting < -1.5) lo = mid; else hi = mid;
        }
        var path = Walk((lo + hi) / 2);
        double shift = joinNorthing - path[^1].Northing;
        return path.Select(p => new Vec3(p.Easting, p.Northing + shift, p.Heading)).ToList();
    }

    // ── 1. Olival: the first turn's side ────────────────────────────────────────────────────────

    [Test]
    public void Olival_both_sides_have_ground_at_the_end_so_ground_alone_cannot_choose_the_side()
    {
        var table = FieldCases.Table(FieldCases.Olival);
        var on = table.Stretches(FieldCases.OlivalPass)[^1];
        Assert.That(on.High.Cause, Is.EqualTo(EndCause.Fence), "with the track, the south fence ahead");
        // Pass 0 (not worked) and pass 2 (worked) both end at that fence, abreast, with room to land.
        foreach (int next in new[] { 0, 2 })
        {
            var there = table.Stretches(next)[^1];
            Assert.That(there.High.Cause, Is.EqualTo(EndCause.Fence), $"pass {next}");
            Assert.That(there.High.CanLand, Is.True, $"pass {next}");
            Assert.That(Math.Abs(there.To - on.To), Is.LessThan(5), $"pass {next}");
        }
    }

    [Test, Ignore(NoPlanner)]
    public void Olival_the_first_turn_goes_to_the_side_not_yet_worked()
    {
        var planner = FieldCases.Planner(FieldCases.Olival);
        var on = planner.Stretches(FieldCases.OlivalPass)[^1].Id;
        var mode = new TurnMode(TurnOrder.Normal);
        var worked = FieldCases.StretchesOf(planner.Stretches, FieldCases.OlivalWorked);
        Assert.That(FirstTurnSide(planner, on, FieldCases.OlivalWay, mode, worked).Across, Is.EqualTo(-1), "pass 0 is not worked");
        // The same place with pass 0 worked and pass 2 not: the other side.
        var mirrored = FieldCases.StretchesOf(planner.Stretches, new[] { 0, 1 });
        Assert.That(FirstTurnSide(planner, on, FieldCases.OlivalWay, mode, mirrored).Across, Is.EqualTo(1), "pass 2 is not worked");
    }

    /// <summary>The first turn's side is not told what is worked yet (#1031, idea 1): this is where it would be.</summary>
    private static FirstSide FirstTurnSide(ITurnPlanner planner, StretchId on, Along way, TurnMode mode, IReadOnlySet<StretchId> worked)
    {
        _ = worked;
        return planner.FirstTurnSide(on, way, mode);
    }

    // ── 2. Ground still to work ─────────────────────────────────────────────────────────────────

    [Test]
    public void Unworked_ground_a_turn_over_a_stretch_still_to_work_is_seen()
    {
        // A rectangle with the passes up it, 8 m apart; passes 0 to 3 worked, the turn from 3 to 4.
        var inputs = FieldCases.Inputs(new List<Vec2> { new(0, 0), new(100, 0), new(100, 200), new(0, 200) }, false,
            new List<IReadOnlyList<Vec2>>(), new PlannerTrack(new List<Vec3> { new(0, 0, 0), new(0, 100, 0) }), FieldCases.FrontBoom(4.7), 8, 2);
        var table = FieldCases.Table(inputs);
        var worked = FieldCases.StretchesOf(table.Stretches, new[] { 0, 1, 2, 3 });
        var from = table.Stretches(3)[0].Id;
        var to = table.Stretches(4)[0].Id;
        List<Vec3> Loop(double e, double n, double r = 2) =>
            Enumerable.Range(0, 24).Select(i => new Vec3(e + r * Math.Sin(i * Math.PI / 12), n + r * Math.Cos(i * Math.PI / 12), 0)).ToList();

        Assert.That(OverUnworked(inputs, table.Stretches, Loop(44, 150), worked, from, to)?.Stretch, Is.EqualTo(table.Stretches(5)[0].Id), "over pass 5");
        Assert.That(OverUnworked(inputs, table.Stretches, Loop(20, 150), worked, from, to), Is.Null, "over pass 2, worked");
        Assert.That(OverUnworked(inputs, table.Stretches, Loop(36, 150), worked, from, to), Is.Null, "over pass 4, landed on");
        Assert.That(OverUnworked(inputs, table.Stretches, Loop(44, table.Stretches(5)[0].To + 1, 0.5), worked, from, to), Is.Null, "past the stretch's end");
    }

    [TestCase("Olival", "normal")]
    [TestCase("Olival", "snake")]
    [TestCase("Baetas", "normal")]
    [TestCase("Baetas", "snake")]
    [Ignore(NoPlanner)]
    public void Unworked_ground_no_turn_of_a_walk_drives_over_a_stretch_still_to_work(string field, string mode)
    {
        var inputs = FieldCases.Corpus(field, 0, FieldCases.FrontBoom(4.7), 8, 2, hard: false);
        var planner = FieldCases.Planner(inputs);
        var start = planner.Stretches(planner.PassRange!.Value.Lowest)[0].Id;
        var walk = PlainWalk.Run(planner, start, Along.WithTrack, PlannerCorpus.Modes.Single(m => m.Name == mode).Mode, across: 1);
        var worked = new HashSet<StretchId> { start };
        foreach (var turn in walk.Turns)
        {
            worked.Add(turn.From);
            var over = OverUnworked(inputs, planner.Stretches, turn.Answer.Path!, worked, turn.From, turn.To);
            Assert.That(over, Is.Null, $"{turn.From} to {turn.To}: point {over?.Pose} of the turn is on {over?.Stretch}, not yet worked");
            worked.Add(turn.To);
        }
    }

    /// <summary>The first point of a turn where the tractor is on the ground of a stretch not yet
    /// worked, other than the one it leaves and the one it lands on; null when there is none. On an
    /// AB line, a pass's ground is the pass spacing wide about it.</summary>
    private static (int Pose, StretchId Stretch)? OverUnworked(PlannerInputs inputs, Func<int, IReadOnlyList<Stretch>> stretches,
        IReadOnlyList<Vec3> path, IReadOnlySet<StretchId> worked, StretchId from, StretchId to)
    {
        double w = inputs.Rig.PassSpacing;
        for (int i = 0; i < path.Count; i++)
        {
            var (s, right) = FieldCases.OnAbLine(inputs, path[i].Easting, path[i].Northing);
            int pass = (int)Math.Round((right - inputs.PassOffset(0)) / w);
            foreach (var st in stretches(pass))
                if (s > st.From && s < st.To && st.Id != from && st.Id != to && !worked.Contains(st.Id)) return (i, st.Id);
        }
        return null;
    }

    // ── 3. The implement lands on the pass ──────────────────────────────────────────────────────

    [Test]
    public void Landing_the_tractor_where_the_stretch_begins_leaves_the_front_boom_off_the_pass_there()
    {
        // Couto Ribeira's pass 21, driven with the track: the last quarter of a turn at 5.4 m joins it,
        // the tractor on the pass just where the stretch begins, coming from pass 23's side.
        var inputs = FieldCases.CoutoBoom();
        var stretch = FieldCases.Table(inputs).Stretches(21)[0];
        var at = FieldCases.Table(inputs).PointOn(21, stretch.From, Along.WithTrack);
        double r = inputs.Settings.Radius, h0 = at.Heading;
        var arc = new List<Vec3>();
        int steps = (int)Math.Ceiling(Math.PI / 2 * r / 0.25);
        for (int k = 0; k <= steps; k++)
        {
            double phi = Math.PI / 2 * (1 - (double)k / steps);
            double side = r * (1 - Math.Cos(phi)), back = r * Math.Sin(phi);
            arc.Add(new Vec3(at.Easting + side * Math.Cos(h0) - back * Math.Sin(h0), at.Northing - side * Math.Sin(h0) - back * Math.Cos(h0), h0 - phi));
        }

        // The boom, 4.7 m ahead of the axle, swings 1.7 m past the pass as the tractor comes round:
        // the first metres of the stretch are worked beside it. A tool behind the axle is on it.
        double boom = ImplementOffPass(inputs, arc, 21, Along.WithTrack, stretch.From);
        var rear = inputs with { Rig = new PlannerRig(new ToolGeometry(ToolMount.RearFixed, 8, 0, -1.0, 0, 0, 0), 8) };
        double behind = ImplementOffPass(rear, arc, 21, Along.WithTrack, stretch.From);
        TestContext.Out.WriteLine($"front boom {boom:F2} m off the pass, rear tool {behind:F2} m");
        Assert.That(boom, Is.EqualTo(1.7).Within(0.1));
        Assert.That(behind, Is.LessThan(TurnJudge.Tolerance));
    }

    [TestCase("Couto, front boom, far end")]
    [TestCase("Couto, front boom, near end")]
    [TestCase("Eucaliptal, trailed drill")]
    [Ignore(NoPlanner)]
    public void Landing_the_implement_is_on_the_pass_where_the_stretch_begins(string landing)
    {
        var (inputs, fromPass, fromIndex, way, toPass, toIndex) = landing switch
        {
            "Couto, front boom, far end" => (FieldCases.CoutoBoom(), 23, 1, Along.WithTrack, 21, 0),
            "Couto, front boom, near end" => (FieldCases.CoutoBoom(), 23, 0, Along.AgainstTrack, 21, 0),
            _ => (FieldCases.Eucaliptal, -38, 1, Along.WithTrack, -37, 1),
        };
        var planner = FieldCases.Planner(inputs);
        var from = planner.Stretches(fromPass)[fromIndex];
        var to = planner.Stretches(toPass)[toIndex];
        var landWay = (Along)(-(int)way);
        var answer = planner.Turn(TurnAsk.From(planner, planner.PointOn(fromPass, from.Exit(way) - 30 * (int)way, way), from.Id, way, to.Id, landWay));
        Assert.That(answer.Path, Is.Not.Null, answer.Refusal?.Sentence());
        double off = ImplementOffPass(inputs, answer.Path!, toPass, landWay, to.Entry(landWay));
        Assert.That(off, Is.LessThanOrEqualTo(TurnJudge.Tolerance), $"the implement is {off:F2} m off pass {toPass} after its stretch begins");
    }

    /// <summary>How far the implement's working centre is from <paramref name="pass"/> at worst from
    /// where the stretch landed on begins: along a turn and 30 m of the pass after it, the implement
    /// placed by the app's own kinematics (<see cref="ImplementSweptPath"/>), coming straight into the
    /// turn. On an AB line.</summary>
    private static double ImplementOffPass(PlannerInputs inputs, IReadOnlyList<Vec3> path, int pass, Along landWay, double stretchEntry)
    {
        var first = path[0];
        var last = path[^1];
        var full = new List<Vec3>();
        for (double d = 20; d > 0; d -= 0.5)
            full.Add(new Vec3(first.Easting - Math.Sin(first.Heading) * d, first.Northing - Math.Cos(first.Heading) * d, first.Heading));
        full.AddRange(path);
        for (double d = 0.5; d <= 30; d += 0.5)
            full.Add(new Vec3(last.Easting + Math.Sin(last.Heading) * d, last.Northing + Math.Cos(last.Heading) * d, last.Heading));
        double worst = 0;
        foreach (var c in ImplementSweptPath.Compute(full, inputs.Rig.Tool).ToolCenter)
        {
            var (s, right) = FieldCases.OnAbLine(inputs, c.Easting, c.Northing);
            if ((s - stretchEntry) * (int)landWay < 0) continue;
            worst = Math.Max(worst, Math.Abs(right - inputs.PassOffset(pass)));
        }
        return worst;
    }

    // ── 4. Eucaliptal: a hard-fence corner mid-pass ─────────────────────────────────────────────

    [Test]
    public void Corner_the_drill_does_not_fit_past_the_notch_so_pass_minus_39_is_cut_there()
    {
        var inputs = FieldCases.Eucaliptal;
        var table = FieldCases.Table(inputs);
        var notch = FieldCases.EucaliptalNotch;
        Assert.That(Math.Abs(FieldCases.OnAbLine(inputs, notch.Easting, notch.Northing).Right - inputs.PassOffset(FieldCases.EucaliptalPass)),
            Is.LessThan(0.1), "the pass runs beside the corner");

        // Going north-east (against the track) from the south lobe, the corner is between two stretches.
        var place = table.Locate(notch, FieldCases.EucaliptalPass, Along.AgainstTrack);
        Assert.That(place.Kind, Is.EqualTo(PlaceKind.BeforeStretch));
        var stretches = table.Stretches(FieldCases.EucaliptalPass);
        var south = stretches.First(s => s.From > place.S);
        var north = stretches.Last(s => s.To < place.S);
        Assert.That(place.Stretch, Is.EqualTo(north.Id));
        Assert.That(south.Low.Cause, Is.EqualTo(EndCause.Fence));
        Assert.That(north.High.Cause, Is.EqualTo(EndCause.Fence));
        TestContext.Out.WriteLine($"south {south.From:F1}..{south.To:F1}, north {north.From:F1}..{north.To:F1}, gap {south.From - north.To:F1} m");

        // A short cut with ground on both sides (the fork's rule: up to 60 m, 20 m clear each side)...
        Assert.That(south.From - north.To, Is.EqualTo(21.5).Within(1));
        Assert.That(Math.Min(south.Length, north.Length), Is.GreaterThan(20));
        // ...made by the corner alone: the next pass runs on past it.
        Assert.That(table.Stretches(FieldCases.EucaliptalPass + 1).Any(s => s.From < place.S && s.To > place.S));
    }

    [TestCase("normal")]
    [TestCase("snake")]
    [Ignore(NoPlanner)]
    public void Corner_the_rest_of_pass_minus_39_comes_next_as_beside_an_obstacle(string mode)
    {
        var inputs = FieldCases.Eucaliptal;
        var planner = FieldCases.Planner(inputs);
        var place = planner.Locate(FieldCases.EucaliptalNotch, FieldCases.EucaliptalPass, Along.AgainstTrack);
        var stretches = planner.Stretches(FieldCases.EucaliptalPass);
        var south = stretches.First(s => s.From > place.S);
        var north = stretches.Last(s => s.To < place.S);

        var next = planner.Next(south.Id, Along.AgainstTrack, PlannerCorpus.Modes.Single(m => m.Name == mode).Mode,
            new DriveState(new HashSet<StretchId> { south.Id }, Across: 1));
        Assert.That(next.Candidates.FirstOrDefault(), Is.EqualTo(new NextStretch(north.Id, Along.AgainstTrack)));

        var answer = planner.Turn(TurnAsk.From(planner, planner.PointOn(FieldCases.EucaliptalPass, south.From + 30, Along.AgainstTrack),
            south.Id, Along.AgainstTrack, north.Id, Along.AgainstTrack));
        Assert.That(answer.Path, Is.Not.Null, answer.Refusal?.Sentence());
        var verdict = new TurnJudge(inputs).Judge(new JudgedTurn(answer.Path!, FieldCases.EucaliptalPass, Along.AgainstTrack, FieldCases.EucaliptalPass, Along.AgainstTrack));
        Assert.That(verdict.Clean, Is.True, verdict.ToString());
    }

    // ── 5. Couto Ribeira's ditch: a low obstacle ────────────────────────────────────────────────

    private static readonly ToolGeometry TractorAlone = new(ToolMount.RearFixed, 0.01, 0, 0, 0, 0, 0);

    [Test]
    public void Ditch_keeping_the_boom_off_it_costs_more_than_twice_what_the_tractor_alone_loses()
    {
        double boom = Lost(FieldCases.FrontBoom(4.7)), tractor = Lost(TractorAlone);
        TestContext.Out.WriteLine($"passes lost to the ditch: {boom:F0} m keeping the boom off, {tractor:F0} m keeping the tractor off");
        Assert.That(boom, Is.GreaterThan(2 * tractor));
        Assert.That(boom - tractor, Is.GreaterThan(100), "8 m passes: 0.08 ha or more in one field");
    }

    [Test, Ignore("Waits on a low obstacle in PlannerField (#1009, #1031 idea 5)")]
    public void Ditch_a_boom_that_may_pass_over_it_loses_only_what_the_tractor_does()
    {
        var f = PlannerCorpus.Field("Couto Ribeira");
        var lowDitch = WithLowDitch(Ditch(FieldCases.FrontBoom(4.7), f.Obstacles));
        var none = FieldCases.Table(Ditch(FieldCases.FrontBoom(4.7), Others(f)));
        var tractorWith = FieldCases.Table(Ditch(TractorAlone, f.Obstacles));
        var tractorWithout = FieldCases.Table(Ditch(TractorAlone, Others(f)));
        var low = FieldCases.Table(lowDitch);
        var (lowest, highest) = none.PassRange!.Value;
        for (int pass = lowest; pass <= highest; pass++)
        {
            double boomLoses = Metres(none, pass) - Metres(low, pass), tractorLoses = Metres(tractorWithout, pass) - Metres(tractorWith, pass);
            Assert.That(boomLoses, Is.EqualTo(tractorLoses).Within(1), $"pass {pass}");
        }
    }

    /// <summary>The planner has one kind of obstacle (#1031, idea 5): this is where the ditch would be
    /// marked low, for a boom that may pass over it.</summary>
    private static PlannerInputs WithLowDitch(PlannerInputs inputs) => inputs;

    private static double Lost(ToolGeometry tool)
    {
        var f = PlannerCorpus.Field("Couto Ribeira");
        var with = FieldCases.Table(Ditch(tool, f.Obstacles));
        var without = FieldCases.Table(Ditch(tool, Others(f)));
        double lost = 0;
        var (lowest, highest) = without.PassRange!.Value;
        for (int pass = lowest; pass <= highest; pass++)
            lost += Metres(without, pass) - Metres(with, pass);
        return lost;
    }

    private static IReadOnlyList<IReadOnlyList<Vec2>> Others(CorpusField f) => f.Obstacles.Where(o => !ReferenceEquals(o, FieldCases.CoutoDitch)).ToList();

    /// <summary>Couto Ribeira, track "1 Principal AB 119 deg", radius 5.4 m, 1.5 m from the boundary, the
    /// fence soft, 8 m passes.</summary>
    private static PlannerInputs Ditch(ToolGeometry tool, IReadOnlyList<IReadOnlyList<Vec2>> obstacles)
    {
        var f = PlannerCorpus.Field("Couto Ribeira");
        return new PlannerInputs(new PlannerField(f.Fence, false, obstacles), new PlannerTrack(f.Tracks[0].Points),
            new PlannerRig(tool, 8), new TurnSettings(5.4, 1.5, TurnSettings.DefaultMaxTurnLength));
    }

    private static double Metres(PassTable table, int pass) => table.Stretches(pass).Sum(s => s.Length);
}
