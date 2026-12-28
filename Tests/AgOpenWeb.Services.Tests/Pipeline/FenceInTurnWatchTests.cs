// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Pipeline;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The hard fence while a U-turn is driven (<see cref="FenceInTurnWatch"/>, fork only): each point of the
/// implement may go no more than <see cref="HardFenceGuard.Margin"/> further over the fence than it was when the
/// turn started; the start is measured afresh when the fence or the implement's width changes, when AutoSteer has come
/// on again and after <see cref="FenceInTurnWatch.Forget"/>; a place or a width it can't measure is said, not passed as
/// inside.
/// </summary>
[TestFixture]
public class FenceInTurnWatchTests
{
    // A fence 100 x 100 m round the origin; an 8 m implement (4 m either side of its centre). Heading 0 is north,
    // so the implement lies east-west, its right end east.
    private static BoundaryPolygon Square(double east = 50) => new()
    {
        Points = new[] { (-50.0, -50.0), (east, -50.0), (east, 50.0), (-50.0, 50.0) }
            .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
        IsHard = true,
    };

    private const double Reach = 4.0;

    // A fence of that many corners on a circle of 50 m round the origin.
    private static List<BoundaryPoint> Round(int corners) => Enumerable.Range(0, corners)
        .Select(i => new BoundaryPoint(50 * Math.Cos(2 * Math.PI * i / corners), 50 * Math.Sin(2 * Math.PI * i / corners), 0))
        .ToList();

    // How many times AutoSteer has come on (GpsPipelineService counts them): the same number all through a turn.
    private const long On = 1;

    [Test]
    public void A_turn_started_inside_is_stopped_once_a_point_is_more_than_half_a_metre_over()
    {
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, all inside");
            Assert.That(watch.Watching, Is.True);
            Assert.That(watch.Look(fence, new Vec3(46.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the right end 0.4 m over");
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "the right end 0.6 m over");
            Assert.That(watch.OverNow, Is.EqualTo(0.6).Within(1e-9));
            Assert.That(watch.OverAtStart, Is.EqualTo(0));
            Assert.That(watch.Watching, Is.False, "a stop forgets the start");
        });
    }

    [Test]
    public void A_turn_started_with_an_end_over_may_go_on_while_it_goes_no_further_than_the_margin()
    {
        // A manual turn on a pass along the west fence: the left end 1 m over when it starts.
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(-47, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, 1 m over");
            Assert.That(watch.Look(fence, new Vec3(-47.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "1.4 m over");
            Assert.That(watch.Look(fence, new Vec3(-40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "back inside");
            Assert.That(watch.Look(fence, new Vec3(-47.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "1.6 m over");
            Assert.That(watch.OverNow, Is.EqualTo(1.6).Within(1e-9));
            Assert.That(watch.OverAtStart, Is.EqualTo(1.0).Within(1e-9));
        });
    }

    [Test]
    public void The_implements_GPS_coming_and_going_gives_no_new_start()
    {
        // The implement goes out 0.1 m a look; every other look its place is its own GPS's, 0.2 m further out. Each
        // source's start is kept, and the second one starts with what the first had gone over already.
        var fence = Square();
        var watch = new FenceInTurnWatch();
        double e = 46, stoppedAt = double.NaN;
        for (int i = 0; i < 40 && double.IsNaN(stoppedAt); i++, e += 0.1)
        {
            bool gps = i % 2 == 1;
            if (watch.Look(fence, new Vec3(e + (gps ? 0.2 : 0), 0, 0), 0, Reach, On, byReceiver: gps) != FenceInTurnWatch.Verdict.Fine)
                stoppedAt = e;
        }
        Assert.That(stoppedAt, Is.EqualTo(46.5).Within(0.15), "stopped half a metre further over by either source");
    }

    [Test]
    public void The_implements_GPS_heard_for_the_first_time_in_a_turn_keeps_what_was_gone_over_already()
    {
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(46, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
            Assert.That(watch.Look(fence, new Vec3(46.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "0.4 m over");
            Assert.That(watch.Look(fence, new Vec3(47.4, 0, 0), 0, Reach, On, byReceiver: true), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "its GPS puts it 1 m further out: no way driven");
            Assert.That(watch.Look(fence, new Vec3(47.6, 0, 0), 0, Reach, On, byReceiver: true), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "0.2 m more, 0.6 m in all");
            Assert.That(watch.OverNow, Is.EqualTo(1.6).Within(1e-9));
        });
    }

    [Test]
    public void Each_point_is_held_to_its_own_start()
    {
        // The turn starts with the left end 1 m over the west fence and the right end 8 m inside. Turned round on
        // the spot, the right end is now 1 m over where the left end was: the furthest over is still 1 m, but the
        // right end crossed the fence by 1 m.
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(-47, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
        Assert.That(HardFenceGuard.Over(fence, new Vec3(-47, 0, Math.PI), Math.PI, Reach), Is.EqualTo(1.0).Within(1e-9),
            "turned round, the furthest over is what it was");

        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(-47, 0, Math.PI), Math.PI, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver));
            Assert.That(watch.OverNow, Is.EqualTo(1.0).Within(1e-9));
            Assert.That(watch.OverAtStart, Is.EqualTo(0));
        });
    }

    [Test]
    public void The_start_is_measured_afresh_when_the_fence_changes()
    {
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(Square(), new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, the right end 2 m inside");

        // The east fence moved in to E 47 under the turn: the right end is 1 m over the new fence, and the start
        // is measured against it, not held to the old fence's.
        var movedIn = Square(east: 47);
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(movedIn, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "measured afresh: 1 m over");
            Assert.That(watch.Look(movedIn, new Vec3(44.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "1.4 m over");
            Assert.That(watch.Look(movedIn, new Vec3(44.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "1.6 m over");
        });

        // The same fence given new points (the app replaces an outline's points, and never moves the points of the
        // one in use) is another outline too.
        var fence = Square();
        watch.Forget();
        Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
        fence.Points = Square(east: 47).Points;
        Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "new points: measured afresh");
        Assert.That(watch.Look(fence, new Vec3(44.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver));
    }

    [Test]
    public void A_corner_moved_a_millimetre_across_a_centimetre_step_keeps_the_start()
    {
        // The stamp rounds each coordinate to the centimetre, so 50.004 -> 50.006 changes it (Sourcery on fork #686).
        // Measured afresh there, the start would be the 0.4 m the turn had already taken the implement over, and it
        // could go 0.5 m further: compared corner by corner, the start stays the turn's own.
        var fence = Square(east: 50.004);
        var moved = Square(east: 50.006);
        var watch = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(moved.OutlineStamp, Is.Not.EqualTo(fence.OutlineStamp), "a millimetre across a rounding step: another stamp");
            Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, all inside");
            Assert.That(watch.Look(fence, new Vec3(46.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "0.396 m over");
            Assert.That(watch.Look(moved, new Vec3(46.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the fence replaced");
            Assert.That(watch.Look(moved, new Vec3(46.7, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "0.694 m over: held to the turn's start, not to where the implement was when the fence was replaced");
            Assert.That(watch.OverAtStart, Is.EqualTo(0));
        });
    }

    [Test]
    public void Edits_that_add_up_past_a_centimetre_are_held_to_the_starts_outline_and_measure_it_afresh()
    {
        // Two edits of 8 mm each: the first keeps the start, the second is 16 mm from the outline the start was
        // measured on (8 mm from the last) and measures it afresh, so small edits never creep (Sourcery on fork #686).
        var watch = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(Square(), new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, all inside");
            Assert.That(watch.Look(Square(east: 49.992), new Vec3(46.39, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "8 mm in: the start kept, 0.398 m over");
            Assert.That(watch.Look(Square(east: 49.984), new Vec3(46.39, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "16 mm in from the start's outline: measured afresh, 0.406 m over");
            Assert.That(watch.Look(Square(east: 49.984), new Vec3(46.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "0.616 m over, 0.21 m further than the new start");
            Assert.That(watch.Look(Square(east: 49.984), new Vec3(46.95, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "0.966 m over, 0.56 m further than the new start");
        });
    }

    [Test]
    public void The_starts_outline_changed_in_place_is_not_compared_and_the_start_is_measured_afresh()
    {
        // The watch keeps a copy of the start's outline (FenceOutline), never the fence's list itself: the app puts a new
        // list in place of an outline's, and were the start's list changed in place, the next outline would be compared
        // with corners the start was never measured on (Sourcery on fork #686): here the east side moved 1 m in, and the
        // new fence 4 mm from that would keep a start of 0 with the implement already 1.4 m over. The copy is of the
        // corners the start was measured on: the start is measured afresh on the new fence.
        var start = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(start, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, all inside");
        ulong before = FenceOutline.HashOf(start.Points);
        start.Points[1] = new BoundaryPoint(49, -50, 0);
        start.Points[2] = new BoundaryPoint(49, 50, 0);
        var replaced = Square(east: 49.004);
        Assert.Multiple(() =>
        {
            Assert.That(FenceOutline.HashOf(start.Points), Is.Not.EqualTo(before), "the list changed in place: another hash");
            Assert.That(watch.Look(replaced, new Vec3(46.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "1.396 m over the new fence: measured afresh, not held to the start's 0");
            Assert.That(watch.Look(replaced, new Vec3(46.8, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "1.796 m over, 0.4 m further than the new start");
            Assert.That(watch.Look(replaced, new Vec3(47.0, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "1.996 m over, 0.6 m further than the new start");
            Assert.That(watch.OverAtStart, Is.EqualTo(0.146).Within(1e-9),
                "the first point 0.6 m further was 0.146 m over at the start measured on the new fence (none was at the old)");
        });
    }

    [Test]
    public void The_outlines_hash_is_of_every_corners_exact_place_and_how_many()
    {
        var corners = Square().Points;
        ulong hash = FenceOutline.HashOf(corners);
        var copy = Square().Points;
        var nudged = Square().Points;
        nudged[2] = new BoundaryPoint(Math.BitIncrement(50.0), 50, 0);
        var swapped = Square().Points;
        (swapped[0], swapped[1]) = (swapped[1], swapped[0]);
        var shorter = Square().Points;
        shorter.RemoveAt(3);
        Assert.Multiple(() =>
        {
            Assert.That(FenceOutline.HashOf(copy), Is.EqualTo(hash), "the same corners: the same hash");
            Assert.That(FenceOutline.HashOf(nudged), Is.Not.EqualTo(hash), "a corner moved by its last bit");
            Assert.That(FenceOutline.HashOf(swapped), Is.Not.EqualTo(hash), "two corners in each other's place");
            Assert.That(FenceOutline.HashOf(shorter), Is.Not.EqualTo(hash), "a corner fewer");
        });
    }

    [Test]
    public void A_fence_moved_by_less_than_a_centimetre_keeps_the_start_and_no_point_by_more_than_that()
    {
        // Every corner within a centimetre of the outline the start was measured on keeps the start (Sourcery on fork
        // #686). Each point's distance to the fence then moves by no more than its corners did, a fiftieth of the
        // margin: with the east side moved 8 mm in, the implement 0.484 m over it is not stopped, and 0.524 m over it
        // is.
        var fence = Square(east: 50.004);
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, all inside");
        long stamp = fence.OutlineStamp;
        var moved = Square(east: 49.996);
        Assert.Multiple(() =>
        {
            Assert.That(moved.OutlineStamp, Is.EqualTo(stamp), "corners moved 8 mm within their centimetre: the same stamp");
            Assert.That(watch.Look(moved, new Vec3(46.48, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "0.484 m over the moved fence, 0.476 m over the fence the start was measured on");
            Assert.That(watch.Look(moved, new Vec3(46.52, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "0.524 m over the moved fence");
        });
    }

    [Test]
    public void A_fence_moved_more_than_a_centimetre_within_its_centimetre_steps_measures_the_start_afresh()
    {
        // Every corner moved 9.8 mm east and 9.8 mm north: 13.9 mm as the crow flies, yet each coordinate stays in its
        // centimetre, so the outline's stamp is the same (Sourcery on fork #686: the stamp kept the start). Compared
        // corner by corner, the start is measured afresh on the moved fence.
        static BoundaryPolygon Fence(double shift) => new()
        {
            Points = new[] { (-50.0049, -50.0049), (49.9951, -50.0049), (49.9951, 49.9951), (-50.0049, 49.9951) }
                .Select(p => new BoundaryPoint(p.Item1 + shift, p.Item2 + shift, 0)).ToList(),
            IsHard = true,
        };
        var fence = Fence(0);
        var moved = Fence(0.0098);
        var watch = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(moved.OutlineStamp, Is.EqualTo(fence.OutlineStamp), "moved within every centimetre: the same stamp");
            Assert.That(watch.Look(fence, new Vec3(46.2951, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "the start, the right end 0.3 m over");
            Assert.That(watch.Look(moved, new Vec3(46.2951, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "the fence moved 13.9 mm: a new start, 0.2902 m over it");
            Assert.That(watch.Look(moved, new Vec3(46.8001, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "0.505 m further than the new start (0.495 m than the old one, which the stamp kept)");
            Assert.That(watch.OverAtStart, Is.EqualTo(0.2902).Within(1e-9).Or.EqualTo(0.0402).Within(1e-9),
                "the worst point's own start on the moved fence (the end or the point a step in); 0.3 or 0.05 on the old one");
        });
    }

    [Test]
    public void Forget_lets_every_copy_of_the_outline_go()
    {
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(Square(), new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start");
        Assert.That(watch.Look(Square(east: 49.996), new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
            "a fence within a centimetre of the start's");
        Assert.That(watch.HoldsAnOutline, Is.True, "the start's copy, the one found close to it, and the last one, held");
        watch.Forget();
        Assert.That(watch.HoldsAnOutline, Is.False, "Forget lets them all go: nothing of a fence is held between turns (Sourcery on fork #686)");

        var fence = Square();
        Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "a new start");
        watch.Forget();
        int copied = watch.OutlinesCopied;
        watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On);
        Assert.That(watch.OutlinesCopied, Is.EqualTo(copied + 1), "the next turn's first look copies the same fence again");
        Assert.That(watch.Look(Square(), new Vec3(double.NaN, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread));
        Assert.That(watch.HoldsAnOutline, Is.False, "a look that can't measure forgets every copy too");
    }

    [Test]
    public void The_outline_is_copied_once_for_each_outline_the_fence_holds()
    {
        var fence = Square();
        var watch = new FenceInTurnWatch();
        for (int i = 0; i < 5; i++) watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On);
        Assert.That(watch.OutlinesCopied, Is.EqualTo(1), "five looks at the same fence: one copy");

        fence.Points[1].Easting = 50.002; // a corner moved in place, 2 mm
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
            Assert.That(watch.OutlinesCopied, Is.EqualTo(2), "the list changed in place: copied again");
            Assert.That(watch.Watching, Is.True, "2 mm from the start's outline: the start kept");
        });

        fence.Points = Square().Points; // a new list, the same corners as the start's
        for (int i = 0; i < 3; i++) watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On);
        Assert.That(watch.OutlinesCopied, Is.EqualTo(3), "a new list: copied once");
    }

    [Test]
    public void The_start_is_measured_afresh_after_Forget_and_when_the_width_changes()
    {
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
        watch.Forget();
        Assert.Multiple(() =>
        {
            Assert.That(watch.Watching, Is.False);
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "after Forget, 0.6 m over is the start");
        });

        watch.Forget();
        Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the right end 2 m inside");
        Assert.Multiple(() =>
        {
            // Sections switched on beside it: 14 m wide, the right end 1 m over, other points looked at.
            Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, 7, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "another width: measured afresh");
            Assert.That(watch.Look(fence, new Vec3(44.6, 0, 0), 0, 7, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver));
        });
    }

    [Test]
    public void A_place_a_heading_or_a_fence_corner_that_is_no_number_is_said_and_never_passed_as_inside()
    {
        var watch = new FenceInTurnWatch();
        var fence = Square();
        Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
        var broken = Square();
        broken.Points[2] = new BoundaryPoint(double.NaN, 50, 0);
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(double.NaN, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread), "a place that is no number");
            Assert.That(watch.Watching, Is.False, "said, the start is forgotten");
            Assert.That(watch.Look(fence, new Vec3(40, double.PositiveInfinity, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread), "an infinite place");
            Assert.That(watch.Look(fence, new Vec3(40, 0, 0), double.NaN, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread), "a heading that is no number");
            Assert.That(watch.Look(broken, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread), "a fence corner that is no number");
        });
    }

    [Test]
    public void The_start_is_measured_afresh_when_AutoSteer_has_come_on_again()
    {
        // AutoSteer switched off by another guard of the cycle and on again by a screen before the next cycle: the
        // watch never saw it off, but the count of the times it came on has moved on, and the turn is measured from
        // where the implement is then (Sourcery on fork #686).
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, all inside");
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On + 1), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "on again: 0.6 m over is the start");
            Assert.That(watch.Look(fence, new Vec3(47.0, 0, 0), 0, Reach, On + 1), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "1.0 m over");
            Assert.That(watch.Look(fence, new Vec3(47.2, 0, 0), 0, Reach, On + 1), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "1.2 m over");
            Assert.That(watch.OverNow - watch.OverAtStart, Is.EqualTo(0.6).Within(1e-9),
                "0.6 m further over than when AutoSteer came on again, not 1.2 m further than at the turn's start");
        });
    }

    [Test]
    public void A_width_that_changes_without_changing_the_number_of_points_is_measured_afresh()
    {
        // 7.8 m and 8 m wide are both 33 points; each point is somewhere else across the implement, so held to the
        // other width's start the points would be compared with the wrong places (Sourcery on fork #686).
        Assert.That(HardFenceGuard.PointsAcross(3.9), Is.EqualTo(HardFenceGuard.PointsAcross(Reach)));
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(40, 0, 0), 0, 3.9, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, 7.8 m wide");
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "8 m wide: measured afresh, 0.6 m over");
            Assert.That(watch.Look(fence, new Vec3(47.2, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "1.2 m over");
        });
    }

    [TestCase(double.NaN, TestName = "A width that is no number is said")]
    [TestCase(double.PositiveInfinity, TestName = "An infinite width is said")]
    [TestCase(-1.0, TestName = "A width under 0 is said")]
    [TestCase(FenceInTurnWatch.MostReach + 0.01, TestName = "A width wider than any implement is said")]
    [TestCase(1e12, TestName = "A width of a billion kilometres is said, not looked at a point every 25 cm")]
    public void A_width_that_is_no_implement_s_is_said_and_never_passed_as_inside(double reach)
    {
        // Looked at only at the centre, an implement whose width is no number was inside while its ends went over;
        // looked at a point every 25 cm, a width typed a million times too wide stalled the cycle (Sourcery on fork
        // #686).
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(Square(), new Vec3(40, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine));
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(Square(), new Vec3(40, 0, 0), 0, reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread));
            Assert.That(watch.Watching, Is.False, "said, the start is forgotten");
        });
    }

    [Test]
    public void The_widest_implement_the_settings_take_and_one_of_no_width_are_looked_at()
    {
        // 64 sections of 50 m: half of it is the most reach; a width of 0 is the implement's centre alone.
        Assert.That(FenceInTurnWatch.MostReach, Is.EqualTo(1600));
        var watch = new FenceInTurnWatch();
        var fence = Square();
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(0, 0, 0), 0, FenceInTurnWatch.MostReach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start");
            Assert.That(watch.Look(fence, new Vec3(0, 0, 0), 0, FenceInTurnWatch.MostReach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the same place");
            Assert.That(watch.Look(fence, new Vec3(0.6, 0, 0), 0, FenceInTurnWatch.MostReach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "its right end 0.6 m further over");

            watch.Forget();
            Assert.That(watch.Look(fence, new Vec3(49.9, 0, 0), 0, 0, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "no width, the centre inside");
            Assert.That(watch.Look(fence, new Vec3(50.4, 0, 0), 0, 0, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the centre 0.4 m over");
            Assert.That(watch.Look(fence, new Vec3(50.6, 0, 0), 0, 0, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "the centre 0.6 m over");
        });
    }

    [Test]
    public void A_fence_replaced_while_a_look_measures_it_is_measured_as_it_was_copied()
    {
        // The host loop replaces the outline's points while the cycle looks (Sourcery on fork #686): the look measures
        // the copy it took, edges and inside test of one outline, and the next look copies the new fence and measures
        // the start afresh on it.
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, the right end 2 m inside");
        var movedIn = Square(east: 47).Points;
        watch.BeforeMeasure = () => { fence.Points = movedIn; watch.BeforeMeasure = null; };
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(44.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "replaced after the copy: the right end measured on the copy, 1.4 m inside it");
            Assert.That(watch.Watching, Is.True, "the start kept: the copy is the start's outline");
            Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "the new fence copied: a new start, 1 m over");
            Assert.That(watch.Look(fence, new Vec3(44.4, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "1.4 m over");
            Assert.That(watch.Look(fence, new Vec3(44.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "1.6 m over: held to the new fence's start");
            Assert.That(watch.OutlinesCopied, Is.EqualTo(2), "one copy for each outline");
        });
    }

    [Test]
    public void A_copy_of_the_outline_measures_the_same_whatever_is_done_to_the_fence_after_it()
    {
        // Edges and inside test are the copy's: the fence's list replaced, a corner of it moved in place, or the list
        // put back, the copy measures what it measured (Sourcery on fork #686: a point was tested inside one outline and
        // measured against another's edges).
        var fence = Square();
        var copy = FenceOutline.Copy(fence.Points)!;
        var place = new Vec3(47.6, 0, 0);
        var asCopied = new double[HardFenceGuard.PointsAcross(Reach)];
        HardFenceGuard.OverEach(copy, place, 0, Reach, asCopied);
        var original = fence.Points;
        original[1].Easting = 45; // the corner object itself moved
        original[2].Easting = 45;
        fence.Points = Square(east: 47).Points;
        var after = new double[asCopied.Length];
        HardFenceGuard.OverEach(copy, place, 0, Reach, after);
        fence.Points = original;
        var putBack = new double[asCopied.Length];
        HardFenceGuard.OverEach(copy, place, 0, Reach, putBack);
        var onTheFenceNow = new double[asCopied.Length];
        HardFenceGuard.OverEach(fence, place, 0, Reach, onTheFenceNow);
        Assert.Multiple(() =>
        {
            Assert.That(asCopied.Max(), Is.EqualTo(1.6).Within(1e-9), "the right end 1.6 m over the copied fence (E 50)");
            Assert.That(after, Is.EqualTo(asCopied), "the fence replaced: the copy measures the same");
            Assert.That(putBack, Is.EqualTo(asCopied), "the list put back, its corners moved: the copy measures the same");
            Assert.That(onTheFenceNow.Max(), Is.EqualTo(6.6).Within(1e-9), "the fence as it is now: its right end 6.6 m over E 45");
            Assert.That(copy.IsOutlineOf(original), Is.False, "the list changed in place is not the copy's outline any more");
        });
    }

    [Test]
    public void A_fence_that_can_t_be_measured_is_said_at_the_look_that_copies_it()
    {
        // Whether the fence can be measured is its copy's: a good fence replaced by one that can't be measured after a
        // look copied it gives that look the good copy's answer, and the next look copies the bad one and says so.
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, the right end 2 m inside");
        var broken = Square().Points;
        broken[1] = new BoundaryPoint(double.NaN, -50, 0);
        watch.BeforeMeasure = () => { fence.Points = broken; watch.BeforeMeasure = null; };
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "replaced after the copy: the good copy measured");
            Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread),
                "the next look copies the fence that can't be measured, and says so");
            Assert.That(watch.Watching, Is.False, "the start is forgotten");
        });

        // One that can't be measured, replaced by a good one, is measured at the next look.
        fence.Points = Square(east: 47).Points;
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "a new start: 1 m over");
            Assert.That(watch.Look(fence, new Vec3(44.6, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver), "1.6 m over");
        });
    }

    [Test]
    public void A_fence_too_big_to_copy_is_said_and_nothing_is_built_for_it()
    {
        // The watch copies no fence of more corners than it holds, nor one whose inside test would be huge (Sourcery on
        // fork #686: the fence's own index was built in the GPS cycle for it); it can't be measured, and says so.
        var watch = new FenceInTurnWatch(mostCorners: 8);
        var big = new BoundaryPolygon { Points = Round(9), IsHard = true };
        var fits = new BoundaryPolygon { Points = Round(8), IsHard = true };
        var oneCornerFarAway = Square().Points;
        oneCornerFarAway[2] = new BoundaryPoint(10_000_000, 50, 0); // 10 000 km east: 2 million strips of 5 m
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(big, new Vec3(0, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread), "9 corners: not copied");
            Assert.That(watch.OutlinesCopied, Is.EqualTo(0), "nothing copied");
            Assert.That(watch.Look(fits, new Vec3(0, 0, 0), 0, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "8 corners: copied and measured");
            Assert.That(watch.OutlinesCopied, Is.EqualTo(1));
            Assert.That(FenceOutline.Copy(oneCornerFarAway), Is.Null, "a corner 10 000 km away: no copy, no index");
            // The square's inside test: its south and north edges in each of its 21 strips, its east and west in one.
            Assert.That(FenceOutline.Copy(Square().Points, mostStripEntries: 44), Is.Not.Null, "44 entries: copied");
            Assert.That(FenceOutline.Copy(Square().Points, mostStripEntries: 43), Is.Null, "44 entries over a bound of 43: no copy");
        });
    }

    [Test]
    public void A_place_worked_out_with_other_settings_measures_the_start_afresh_from_that_place()
    {
        // The tool offset changed in a turn moves every point at once (Sourcery on fork #686: that move was taken as
        // the turn's and stopped AutoSteer). The pipeline gives each place with the stamp of the settings it was worked
        // out with (the stamp the 100 Hz control loop published with it, and the offset added), so a place the loop
        // has not yet worked out with the new settings still carries the old stamp, and the first place that does
        // carries the new one, however late it comes.
        const int before = 11, after = 22;
        var fence = Square();
        var watch = new FenceInTurnWatch();
        Assert.That(watch.Look(fence, new Vec3(44, 0, 0), 0, Reach, On, before), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "the start, the right end 2 m inside");
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(44.2, 0, 0), 0, Reach, On, before), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "the old settings' place, held to its start");
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On, after), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "moved 2.4 m by the new offset: measured afresh, 0.6 m over");
            Assert.That(watch.Look(fence, new Vec3(47.0, 0, 0), 0, Reach, On, after), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "1.0 m over");
            Assert.That(watch.Look(fence, new Vec3(47.2, 0, 0), 0, Reach, On, after), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "1.2 m over: held to the first place the new settings gave, the settings unchanged since");
        });

        // The settings put back are another change too.
        Assert.Multiple(() =>
        {
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On, after), Is.EqualTo(FenceInTurnWatch.Verdict.Fine), "a new start: 0.6 m over");
            Assert.That(watch.Look(fence, new Vec3(44.2, 0, 0), 0, Reach, On, before), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "back to the old settings: measured afresh, 1.8 m inside");
            Assert.That(watch.Look(fence, new Vec3(46.6, 0, 0), 0, Reach, On, before), Is.EqualTo(FenceInTurnWatch.Verdict.FurtherOver),
                "0.6 m over with the old settings: held to their start");
        });
    }

    [Test]
    public void A_fence_whose_inside_tests_walk_more_edges_than_one_look_walks_is_said()
    {
        // A fence of 60 003 corners that runs back and forth within 4 m of easting: every edge is in one strip of its
        // inside test, so each point of an implement laid along it walks all of them. A 400 m implement's 1 601 points
        // walked some 96 million edges in one GPS cycle (Sourcery on fork #686). Past the most one look walks the points
        // not tested are no number: said as a place it can't read (AutoSteer off), not passed as inside. A narrow
        // implement on the same fence, whose tests fit, is watched.
        const int teeth = 60000;
        var points = new List<BoundaryPoint> { new(0, 0, 0) };
        for (int k = 0; k <= teeth; k++) points.Add(new BoundaryPoint(k % 2 == 0 ? 3 : 4, 600.0 * k / teeth, 0));
        points.Add(new BoundaryPoint(0, 600, 0));
        var fence = new BoundaryPolygon { Points = points, IsHard = true };
        // Heading east: the implement lies north-south along the fence at E 1.6, all of it inside.
        var along = new Vec3(1.6, 300, Math.PI / 2);
        var wide = new FenceInTurnWatch();
        var narrow = new FenceInTurnWatch();
        Assert.Multiple(() =>
        {
            Assert.That(FenceOutline.Copy(points), Is.Not.Null, "a fence the check copies");
            Assert.That(wide.Look(fence, along, Math.PI / 2, 200, On), Is.EqualTo(FenceInTurnWatch.Verdict.Unread),
                "1 601 points of 60 003 edges each: past the most one look walks");
            Assert.That(narrow.Look(fence, along, Math.PI / 2, Reach, On), Is.EqualTo(FenceInTurnWatch.Verdict.Fine),
                "33 points: under it");
            Assert.That(narrow.Watching, Is.True);
        });
    }
}
