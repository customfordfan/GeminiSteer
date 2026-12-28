// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;

using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// #411: a tap on the U-turn arrow swaps the planned turn to the other side, as AgOpenGPS's
/// SwapDirection does. The turn and the pass it lands on move together: in skip-worked
/// (snake) and alternative modes the swap used to flip only the arc, while the next pass
/// and the pass CompleteTurn jumps to stayed on the planned side. A side with no pass
/// inside the field keeps the planned turn.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class DirectionSwapTests
{
    // 6 m passes on an AB line north along x = 0: pass n's centre is at x = 6n + 3.
    // Fence at ±60, turn line 16 m inside it: passes -7..6 lie inside the cultivated area.
    private const double Width = 6;
    private static double PassX(int n) => n * Width + Width / 2;

    // ── Normal ───────────────────────────────────────────────────────────

    [Test]
    public void Normal_Swap_TurnsTheOtherWayOntoTheOtherNeighbour()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        Assert.That(turn.IsTurnLeft, Is.True, "the scenario: from pass 0 the planner turns left, onto pass -1");
        Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(-1)).Within(0.01));

        turn.NextUTurnDirectionLeftOverride = false;
        bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.IsTurnLeft, Is.False);
            Assert.That(turn.NextUTurnDirectionLeftOverride, Is.Null, "taken by this turn, never a later one");
            Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(1)).Within(0.01));
            Assert.That(turn.TurnPath, Is.Not.Null);
            Assert.That(turn.TurnPath![^1].Easting, Is.EqualTo(PassX(1)).Within(0.5), "the exit leg lands on pass 1");
        });
    }

    [Test]
    public void Normal_SwapTowardsTheFence_KeepsThePlannedTurn()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(6); // the last pass before the east fence

        bench.Tick(guidance, turn);
        Assert.That(turn.IsTurnLeft, Is.True, "the scenario: the only pass to turn onto is pass 5, to the west");

        turn.NextUTurnDirectionLeftOverride = false;
        var effects = bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.IsTurnLeft, Is.True, "pass 7 is outside the field");
            Assert.That(turn.NextUTurnDirectionLeftOverride, Is.Null);
            Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(5)).Within(0.01));
            Assert.That(effects.StatusMessage, Does.Contain("not changed"));
        });
    }

    // ── Normal: the side holds while the turn is planned again (#577) ─────

    [TestCase(1)]
    [TestCase(3)]
    public void Normal_Swap_HoldsWhenTheSkipChanges(int newSkip)
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(-1);

        bench.Tick(guidance, turn);
        Assert.That(turn.IsTurnLeft, Is.True, "the scenario: the planner turns left");
        turn.NextUTurnDirectionLeftOverride = false;
        bench.Tick(guidance, turn);
        Assert.That(turn.IsTurnLeft, Is.False, "swapped to the right");

        // The skip buttons: the pipeline drops the planned turn and the next tick plans again.
        bench.SkipRows = newSkip;
        YouTurnStateMachine.DiscardPlannedTurn(turn);
        bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.IsTurnLeft, Is.False, "still to the right, as the operator set it");
            Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(-1 + newSkip + 1)).Within(0.01));
        });
    }

    // #585: the skip (and the skip mode) changed while the turn was being driven. The turn was
    // built to land on one pass; completing it must put guidance on that pass, not on the pass
    // the new skip would have chosen from where the turn started.
    [TestCase(false)]
    [TestCase(true)]
    public void Normal_SkipChangedDuringTheTurn_LandsOnThePassTheTurnWasBuiltFor(bool alternateToo)
    {
        var bench = new Bench(skipRows: 3);
        var (guidance, turn) = bench.OnPass(-1);
        bench.Tick(guidance, turn);
        double plannedX = turn.NextTrack!.Points[0].Easting;
        int planned = (int)Math.Round((plannedX - Width / 2) / Width); // PassX inverted
        Assert.That(Math.Abs(planned - -1), Is.EqualTo(4), "the scenario: skip 3 moves four passes");

        turn.IsTriggered = turn.IsExecuting = true; // driving the turn
        bench.SkipRows = 0;
        bench.Alternate = alternateToo;
        bench.Complete(guidance, turn);

        Assert.That(guidance.HowManyPathsAway, Is.EqualTo(planned),
            "on the pass the turn reached, not one picked with the new skip");
    }

    [Test]
    public void Normal_SkipChangedDuringTheTurn_AppliesFromTheNextTurn()
    {
        var bench = new Bench(skipRows: 3);
        var (guidance, turn) = bench.OnPass(-1);
        bench.Tick(guidance, turn);
        turn.IsTriggered = turn.IsExecuting = true;
        bench.SkipRows = 0;
        bench.Complete(guidance, turn);
        int landed = guidance.HowManyPathsAway;

        int next = bench.TurnAndComplete(guidance, turn);
        Assert.That(Math.Abs(next - landed), Is.EqualTo(1), "the next turn moves by the new skip");
    }

    // #588: stopped in the turn and reversed back out of it. Guidance reports the path left;
    // the turn didn't happen, so guidance stays on the pass and the turn is planned again.
    [Test]
    public void ReversedOutOfTheTurn_StaysOnThePass_AndPlansTheTurnAgain()
    {
        var bench = new Bench(skipRows: 3);
        var (guidance, turn) = bench.OnPass(-1);
        bench.Tick(guidance, turn);
        turn.IsTriggered = turn.IsExecuting = true;

        guidance.IsReverse = true;
        var effects = bench.Complete(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(guidance.HowManyPathsAway, Is.EqualTo(-1), "still on the pass it backed out to");
            Assert.That(turn.IsExecuting, Is.False);
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(effects.TurnCompleted, Is.False, "nothing was completed");
        });

        guidance.IsReverse = false;
        bench.Tick(guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "driving forward again, the turn is planned again");
        int planned = (int)Math.Round((turn.NextTrack!.Points[0].Easting - Width / 2) / Width);
        Assert.That(Math.Abs(planned - -1), Is.EqualTo(4), "to the same pass as before");
    }

    [Test]
    public void KTurn_InReverse_StillCompletes()
    {
        var bench = new Bench(skipRows: 0);
        ConfigurationStore.Instance.Guidance.UTurnStyle = 1;
        var (guidance, turn) = bench.OnPass(-1);
        bench.Tick(guidance, turn);
        turn.IsTriggered = turn.IsExecuting = true;

        guidance.IsReverse = true;
        bench.Complete(guidance, turn);
        Assert.That(guidance.HowManyPathsAway, Is.Not.EqualTo(-1), "a K-turn's reversing is part of the turn");
    }

    [Test]
    public void Normal_Swap_IsForTheOneTurn()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(-3);

        Assert.That(bench.TurnAndComplete(guidance, turn, swap: true), Is.EqualTo(-2), "the scenario: swapped east");
        Assert.That(turn.HeldDirectionLeft, Is.Null, "the side was for that turn");
        YouTurnStateMachine.DiscardPlannedTurn(turn);
        Assert.That(turn.NextUTurnDirectionLeftOverride, Is.Null, "a later plan is not swapped");
    }

    // ── Normal: no pass to turn onto (#570, Graeme's later dump) ─────────

    [Test]
    public void Normal_NoPassToTurnOnto_SoundsOnce_UntilUTurnIsSwitchedOff()
    {
        // 20 rows skipped: the passes 21 away either side are outside the field.
        var bench = new Bench(skipRows: 20);
        var (guidance, turn) = bench.OnPass(0);

        var first = bench.Tick(guidance, turn);
        var second = bench.Tick(guidance, turn);
        bench.SwitchedOff();
        var afterOff = bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(first.StatusMessage, Does.Contain("End of field"));
            Assert.That(first.TurnCreationFailedSound, Is.True, "the operator must take over: say so");
            Assert.That(second.TurnCreationFailedSound, Is.False, "once, not every cycle");
            Assert.That(afterOff.TurnCreationFailedSound, Is.True, "U-turn off and on: again");
        });
    }

    // ── Normal: the work goes on across the field (#523) ──────────────────

    [Test]
    public void Normal_FromTheFieldEdge_KeepsSteppingAcrossTheField()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(-7); // the westmost pass: the only way on is east

        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(-6));
        // Both neighbours of -6 are inside the field; -7 is the pass just worked.
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(-5), "on east, not back onto pass -7");
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(-4));
    }

    [Test]
    public void Normal_AfterASwappedTurn_CarriesOnToTheNewSide()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(-3);

        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(-4), "the scenario: the first turn goes west");
        Assert.That(bench.TurnAndComplete(guidance, turn, swap: true), Is.EqualTo(-3), "swapped: east");
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(-2), "on east, not back onto pass -4");
    }

    // ── Skip worked passes (snake) ───────────────────────────────────────

    [Test]
    public void Snake_Swap_TurnsOntoTheNearestPassOnTheOtherSide()
    {
        var bench = new Bench(skipRows: 0, skipWorked: true);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        int planned = turn.ReturnPassTargetPath!.Value;
        int side = Math.Sign(planned);
        bool plannedLeft = turn.IsTurnLeft;

        turn.NextUTurnDirectionLeftOverride = !plannedLeft;
        bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.IsTurnLeft, Is.EqualTo(!plannedLeft));
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-side), "the neighbour on the other side");
            Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(-side)).Within(0.01),
                "the next pass is drawn on the side the turn now goes to");
            Assert.That(turn.NextTrackTurnOffset, Is.EqualTo(Width).Within(0.01));
            Assert.That(turn.TurnPath, Is.Not.Null);
        });
    }

    [Test]
    public void Snake_Swap_SkipsAWorkedPass_LikeGetNextNotWorkedTrack()
    {
        var bench = new Bench(skipRows: 0, skipWorked: true);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        int side = Math.Sign(turn.ReturnPassTargetPath!.Value);
        bench.Track.MarkPathWorked(-side);

        turn.NextUTurnDirectionLeftOverride = !turn.IsTurnLeft;
        bench.Tick(guidance, turn);

        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-2 * side), "the neighbour is worked: the next one over");
    }

    [Test]
    public void Snake_SwapToThePlannedSide_ChangesNothing()
    {
        var bench = new Bench(skipRows: 0, skipWorked: true);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        int planned = turn.ReturnPassTargetPath!.Value;

        turn.NextUTurnDirectionLeftOverride = turn.IsTurnLeft;
        bench.Tick(guidance, turn);

        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(planned));
        Assert.That(turn.NextUTurnDirectionLeftOverride, Is.Null);
    }

    [Test]
    public void Snake_AfterASwappedTurn_TheSnakeIsPlannedAgainFromTheNewPass()
    {
        var bench = new Bench(skipRows: 0, skipWorked: true);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        turn.NextUTurnDirectionLeftOverride = !turn.IsTurnLeft;
        bench.Tick(guidance, turn);
        int target = turn.ReturnPassTargetPath!.Value;

        turn.IsTriggered = turn.IsExecuting = true; // driven to the end
        bench.Complete(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(guidance.HowManyPathsAway, Is.EqualTo(target), "the turn ends on the pass it was swapped to");
            Assert.That(turn.SnakeSequence, Is.Null, "rebuilt from this pass by the next turn");
            Assert.That(turn.SnakeIndex, Is.EqualTo(-1));
        });
    }

    // Eucaliptal, 3 Dec 2026, four rows skipped: the arrow sent the turn to the other side, off the
    // snake order, and the order planned again from the pass it landed on went back the way the
    // operator had turned away from, so the next turn crossed back and the arrow had to be pressed
    // at every end. The order now goes on the way the arrow's turn went. Fork only.
    [Test]
    public void Snake_AfterASwappedTurn_TheNextTurnsGoOnTheWayTheArrowSentIt()
    {
        // 6 m passes -17..16 inside the turn line: room for the lanes of five passes.
        var bench = new Bench(skipRows: 4, skipWorked: true, halfWidth: 120);
        var (guidance, turn) = bench.OnPass(-7);

        bench.Tick(guidance, turn);
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-12), "the scenario: the order goes on to lower passes");
        bench.PlanAndTrigger(guidance, turn, swap: true);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnOnArrowSide, Is.True, "the turn started is the arrow's");
            Assert.That(turn.HeldDirectionLeft, Is.Null, "the arrow's side is forgotten once the turn starts");
        });
        Assert.That(bench.CompleteAndStand(guidance, turn), Is.EqualTo(-2), "swapped: five passes the other way");
        bench.Track.MarkPathWorked(-7);

        Assert.Multiple(() =>
        {
            Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(3), "on the way the arrow sent it, not back to -12");
            Assert.That(turn.SnakeOrderWay, Is.Zero, "used by the order planned from -2, and no more");
            Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(8), "and on along that order");
        });
    }

    [Test]
    public void Snake_AnArrowRefused_LeavesATurnThatIsNotTheArrows()
    {
        // On 14, near the high edge: the arrow asks for the side with no pass in the field, is
        // refused, and the turn goes the planned way. It is not the arrow's turn, so landed off the
        // order it would not set the next order's way (Sourcery on fork #474).
        var bench = new Bench(skipRows: 4, skipWorked: true, halfWidth: 120);
        var (guidance, turn) = bench.OnPass(14);

        bench.Tick(guidance, turn);
        int planned = turn.ReturnPassTargetPath!.Value;
        Assert.That(planned, Is.LessThan(14), "the scenario: the planned turn goes to lower passes");
        bench.PlanAndTrigger(guidance, turn, swap: true);

        Assert.Multiple(() =>
        {
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(planned), "the arrow refused: the planned turn");
            Assert.That(turn.TurnOnArrowSide, Is.False, "not the arrow's turn");
        });

        // Driven to its end it lands on the order's pass: the order goes on, no way of its own set
        // (Sourcery on fork #519: the flag before the turn ended was all the test looked at).
        Assert.That(bench.CompleteAndStand(guidance, turn), Is.EqualTo(planned));
        Assert.Multiple(() =>
        {
            Assert.That(turn.SnakeOrderWay, Is.Zero, "a refused arrow sets no way for the next order");
            Assert.That(turn.TurnOnArrowSide, Is.False);
        });
        bench.Track.MarkPathWorked(14);
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(planned - 5), "on along the order planned before the arrow");
    }

    [Test]
    public void Snake_AnArrowRefused_ThatLandsOffTheOrder_SetsNoWayForTheNextOrder()
    {
        // The same refused arrow on 14, the turn landing off the order (as a turn onto the nearest
        // pass still to do lands when the order's pass has no room at this end; this square field
        // gives every pass room, so its landing is moved to pass 12 before the turn ends). Off the
        // order the snake is planned again from where the turn landed, the way with the shorter moves:
        // only the arrow's turn sets that way (Sourcery on fork #519). With the arrow's side not
        // checked at the landing, the order went on to lower passes, as this turn went.
        var bench = new Bench(skipRows: 4, skipWorked: true, halfWidth: 120);
        var (guidance, turn) = bench.OnPass(14);

        bench.Tick(guidance, turn);
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(9), "the scenario: the order's next pass");
        bench.PlanAndTrigger(guidance, turn, swap: true);
        Assert.That(turn.TurnOnArrowSide, Is.False, "the scenario: the arrow refused");

        turn.ReturnPassTargetPath = 12;
        Assert.That(bench.CompleteAndStand(guidance, turn), Is.EqualTo(12));
        Assert.Multiple(() =>
        {
            Assert.That(turn.SnakeSequence, Is.Null, "off the order: planned again from here");
            Assert.That(turn.SnakeOrderWay, Is.Zero, "a refused arrow sets no way for the next order");
        });
    }


    [Test]
    public void Snake_ATurnTheArrowLeftAsPlanned_KeepsTheOrder()
    {
        var bench = new Bench(skipRows: 4, skipWorked: true, halfWidth: 120);
        var (guidance, turn) = bench.OnPass(-7);

        bench.Tick(guidance, turn);
        turn.NextUTurnDirectionLeftOverride = turn.IsTurnLeft; // the arrow pointed the way the order goes
        var sequence = turn.SnakeSequence;

        Assert.Multiple(() =>
        {
            Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(-12));
            Assert.That(turn.SnakeSequence, Is.SameAs(sequence), "on the order: nothing planned again");
            Assert.That(turn.SnakeOrderWay, Is.Zero);
        });
    }

    [Test]
    public void Snake_AfterAPlannedTurn_TheSnakeGoesOn()
    {
        var bench = new Bench(skipRows: 0, skipWorked: true);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        var sequence = turn.SnakeSequence;
        int planned = turn.ReturnPassTargetPath!.Value;

        turn.IsTriggered = turn.IsExecuting = true;
        bench.Complete(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(guidance.HowManyPathsAway, Is.EqualTo(planned));
            Assert.That(turn.SnakeSequence, Is.SameAs(sequence));
            Assert.That(turn.SnakeIndex, Is.EqualTo(1));
        });
    }

    // ── Alternative ──────────────────────────────────────────────────────

    [Test]
    public void Alternative_Swap_TurnsOntoThePatternPassOnTheOtherSide()
    {
        var bench = new Bench(skipRows: 1, alternate: true);
        var (guidance, turn) = bench.OnPass(0);

        bench.Tick(guidance, turn);
        int planned = turn.ReturnPassTargetPath!.Value;
        Assert.That(Math.Abs(planned), Is.EqualTo(2), "the scenario: skip 1 moves two passes");
        bool plannedLeft = turn.IsTurnLeft;

        turn.NextUTurnDirectionLeftOverride = !plannedLeft;
        bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.IsTurnLeft, Is.EqualTo(!plannedLeft));
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-planned));
            Assert.That(turn.AltSign, Is.EqualTo(Math.Sign(-planned)), "the pattern alternates on from the new side");
            Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(-planned)).Within(0.01));
        });
    }

    // ── The lines shown with a turn (#591) ──────────────────────────────

    // An alternative-skip turn: the next pass shown (cyan) is where the turn ends and the line
    // steered after it, nudge included. It used to leave the nudge out and sat beside the turn.
    [TestCase(false)]
    [TestCase(true)]
    public void PlannedPass_NextPassShown_HasTheNudge(bool alternate)
    {
        var bench = new Bench(skipRows: 1, skipWorked: !alternate, alternate: alternate);
        var (guidance, turn) = bench.OnPass(0);
        guidance.NudgeOffset = 2.0;

        bench.Tick(guidance, turn);
        int target = turn.ReturnPassTargetPath!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(turn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(target) + 2.0).Within(0.01));
            Assert.That(turn.TurnPath![^1].Easting, Is.EqualTo(PassX(target) + 2.0).Within(0.5), "the turn ends there too");
        });
    }

    // Halfway round the turn the tractor heads the other way. Which way the pass is driven stays
    // as it was until the turn completes: it places the old pass's line with a tool offset, which
    // jumped by twice the offset halfway round the arc.
    [Test]
    public void DrivingTheTurn_TheDirectionIsHeldUntilItCompletes()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(0);
        bench.Tick(guidance, turn);
        Assert.That(guidance.IsHeadingSameWay, Is.True, "the scenario: heading north along the line");

        turn.IsTriggered = turn.IsExecuting = true;
        bench.Heading = 180; // round the arc, heading south
        bench.TickAny(guidance, turn);

        Assert.That(guidance.IsHeadingSameWay, Is.True);
    }

    [Test]
    public void AfterTheTurn_TheNewDirectionIsTaken()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(0);
        bench.Heading = 180;
        bench.TickAny(guidance, turn);
        Assert.That(guidance.IsHeadingSameWay, Is.False);
    }

    // ── A snake order made for another field ────────────────────────────

    // The order was planned before the headland or boundary changed: its next pass (9, x = 57)
    // is now outside the turn line (passes -7..6 are inside). The turn must not go there: the
    // snake is planned again for the field as it is.
    [Test]
    public void Snake_NextPassOfTheOrderOutsideTheField_PlansTheOrderAgain()
    {
        var bench = new Bench(skipRows: 0, skipWorked: true);
        var (guidance, turn) = bench.OnPass(0);
        turn.SnakeSequence = new List<int> { 0, 9, -1 };
        turn.SnakeIndex = 0;

        bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.ReturnPassTargetPath, Is.Not.EqualTo(9));
            Assert.That(turn.ReturnPassTargetPath, Is.InRange(-7, 6), "a pass inside the field");
            Assert.That(turn.SnakeSequence, Does.Not.Contain(9));
        });
    }

    // ── The end of the field ────────────────────────────────────────────

    // Pass 6 is the last inside. Turning onto it from 5, the next pass that way (7) is outside:
    // the only pass inside is 5, just worked. The field is done; the turn used to go back onto 5.
    [Test]
    public void Normal_LastPass_EndsTheFieldInsteadOfTurningBackOntoTheWorkedPass()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(5);
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(6), "the scenario: 5 -> 6, the last pass");

        var effects = bench.Tick(guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "no turn back onto pass 5");
            Assert.That(effects.StatusMessage, Is.EqualTo("End of field reached"));
        });
    }

    [Test]
    public void Normal_LastPass_TheArrowStillTurnsBack()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(5);
        bench.TurnAndComplete(guidance, turn);

        bench.Tick(guidance, turn);
        turn.NextUTurnDirectionLeftOverride = true; // left, heading north: toward pass 5
        bench.Tick(guidance, turn);

        Assert.That(turn.TurnPath, Is.Not.Null);
    }

    // Skip 1 from pass 4: onto 6, the last. Turning back goes two passes, onto 4, just worked.
    [Test]
    public void SkipRows_LastPass_EndsTheFieldToo()
    {
        var bench = new Bench(skipRows: 1);
        var (guidance, turn) = bench.OnPass(4);
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(6));

        var effects = bench.Tick(guidance, turn);

        Assert.That(turn.TurnPath, Is.Null, "no turn back onto pass 4");
        Assert.That(effects.StatusMessage, Is.EqualTo("End of field reached"));
    }

    // After a turn the operator moved to the last pass (a snap, or drove there): it was not
    // reached by a turn, so the inside side is the way.
    [Test]
    public void Normal_MovedToTheLastPass_TurnsInward()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(4);
        Assert.That(bench.TurnAndComplete(guidance, turn), Is.EqualTo(5));
        var (_, fresh) = bench.OnPass(6);
        guidance.HowManyPathsAway = 6;

        bench.Tick(guidance, fresh);

        Assert.That(fresh.PlannedNextPath, Is.EqualTo(5));
    }

    // The tractor starts on the last pass: before any turn, the inside side is the way.
    [Test]
    public void Normal_StartingOnTheLastPass_TurnsInward()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(6);

        bench.Tick(guidance, turn);

        Assert.That(turn.PlannedNextPath, Is.EqualTo(5));
    }

    // ── Alternative skip switched on mid-field: it goes on the way the turns were going ──

    /// <summary>
    /// The turns had been stepping east (pass -5 to -4); alternative skip (1 row) switched on
    /// then: its first turn must go on east, away from the worked passes, as AgOpenGPS's
    /// alternating isTurnLeft carries on from the last turn. It took its side from the pass
    /// number's sign instead (west, from a negative pass) and went back over pass -5 to -6
    /// (turn intervention T4, SKIP-TURNS-BACK). Normal turns already keep the direction (#523).
    /// </summary>
    [Test]
    public void Alternate_SwitchedOnMidField_KeepsTheDirectionTheTurnsWereGoing()
    {
        var bench = new Bench(skipRows: 0);
        var (guidance, turn) = bench.OnPass(-5);
        bench.Tick(guidance, turn);
        bool east = turn.NextTrack!.Points[0].Easting > PassX(-5);
        int landed = bench.TurnAndComplete(guidance, turn, swap: !east);
        Assume.That(landed, Is.EqualTo(-4), "the scenario: a turn from pass -5 east onto -4");

        bench.SkipRows = 1;
        bench.Alternate = true;
        YouTurnStateMachine.DiscardPlannedTurn(turn);
        bench.Tick(guidance, turn);

        double nextX = turn.NextTrack!.Points[0].Easting;
        Assert.That(nextX, Is.GreaterThan(PassX(-4)),
            $"the first alternative turn goes on east (next pass at x {nextX:F1}, pass -4 at {PassX(-4):F1})");
    }

    // ── Bench ────────────────────────────────────────────────────────────

    /// <summary>The real planner on a 120 m square field (6 m tool, 8 m radius, 16 m legs).</summary>
    private sealed class Bench
    {
        private readonly YouTurnStateMachine _sm;
        private readonly Boundary _boundary;
        private readonly List<Vec3> _turnLine;
        private readonly bool _skipWorked;

        /// <summary>Alternative skip mode; the operator can switch it at any time.</summary>
        public bool Alternate { get; set; }

        /// <summary>The skip; changing it is what the pipeline does on the skip buttons.</summary>
        public int SkipRows { get; set; }
        private double _x;

        /// <summary>The tractor's heading (degrees); north, along the line, unless a test turns it.</summary>
        public double Heading { get; set; }

        public Models.Track.Track Track { get; }

        public Bench(int skipRows, bool skipWorked = false, bool alternate = false, double halfWidth = 60)
        {
            ConfigurationStore.SetInstance(new ConfigurationStore());
            var c = ConfigurationStore.Instance;
            c.Vehicle.Wheelbase = 2.5;
            c.Vehicle.MaxSteerAngle = 35;
            c.Tool.Overlap = 0;
            c.NumSections = 1;
            c.Tool.SetSectionWidth(0, (int)(Width * 100));
            c.Guidance.UTurnRadius = 8.0;
            c.Guidance.UTurnExtension = 16.0;
            c.Guidance.UTurnDistanceFromBoundary = 2.0;
            c.Guidance.UTurnStyle = 0;

            var offset = new PolygonOffsetService();
            var creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, offset, c);
            var pathing = new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, c);
            _sm = new YouTurnStateMachine(creation, pathing, NullLogger<YouTurnStateMachine>.Instance, c);

            double h = halfWidth;
            var outer = new List<Vec2> { new(-h, -h), new(h, -h), new(h, h), new(-h, h) };
            _boundary = new Boundary
            {
                OuterBoundary = new BoundaryPolygon
                {
                    Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                },
            };
            _turnLine = offset.CalculatePointHeadings(offset.CreateInwardOffset(outer, 16.0)!);
            Track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
            SkipRows = skipRows;
            _skipWorked = skipWorked;
            Alternate = alternate;
        }

        /// <summary>The tractor on pass <paramref name="pass"/>, heading north, 64 m before the turn line.</summary>
        public (GuidanceWorkingState, YouTurnWorkingState) OnPass(int pass)
        {
            _x = PassX(pass);
            return (new GuidanceWorkingState { HowManyPathsAway = pass }, new YouTurnWorkingState { IsEnabled = true });
        }

        // Where the tractor is when it is not standing on its pass 64 m before the turn line (Trigger).
        private Position? _at;

        private YouTurnStateMachine.TickContext Ctx() => new(
            _at ?? new Position { Easting = _x, Northing = -20, Heading = Heading, Speed = 2.78 },
            Track, _boundary, _turnLine,
            UTurnSkipRows: SkipRows, IsSkipWorkedMode: _skipWorked,
            HeadlandCalculatedWidth: 16.0, HeadlandDistance: 16.0,
            IsAlternateSkipMode: Alternate);

        public YouTurnEffects Tick(GuidanceWorkingState guidance, YouTurnWorkingState turn)
        {
            var effects = _sm.Tick(Ctx(), guidance, turn);
            Assert.That(turn.IsExecuting, Is.False, "the tractor is still far short of the turn");
            return effects;
        }

        /// <summary>One cycle, whatever the turn is doing.</summary>
        public YouTurnEffects TickAny(GuidanceWorkingState guidance, YouTurnWorkingState turn) => _sm.Tick(Ctx(), guidance, turn);

        public void SwitchedOff() => _sm.OnYouTurnSwitchedOff();

        public YouTurnEffects Complete(GuidanceWorkingState guidance, YouTurnWorkingState turn) =>
            _sm.CompleteFromGuidance(Ctx(), guidance, turn);

        /// <summary>Plan a turn (swapped to the other side if asked), drive it, and stand on the
        /// pass it lands on, 64 m before the turn line again.</summary>
        public int TurnAndComplete(GuidanceWorkingState guidance, YouTurnWorkingState turn, bool swap = false)
        {
            PlanAndTrigger(guidance, turn, swap);
            return CompleteAndStand(guidance, turn);
        }

        /// <summary>Plan a turn (swapped to the other side if asked) and drive onto its path: the
        /// state machine starts it, as on the field (Sourcery on fork #474: set by hand, the turn
        /// skipped what its start does).</summary>
        public void PlanAndTrigger(GuidanceWorkingState guidance, YouTurnWorkingState turn, bool swap = false)
        {
            Tick(guidance, turn);
            if (swap)
            {
                turn.NextUTurnDirectionLeftOverride = !turn.IsTurnLeft;
                Tick(guidance, turn);
            }
            var path = turn.TurnPath!;
            var a = path[0];
            var b = path[1];
            double heading = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) * 180 / Math.PI;
            _at = new Position { Easting = a.Easting, Northing = a.Northing, Heading = heading < 0 ? heading + 360 : heading, Speed = 2.78 };
            try { _sm.Tick(Ctx(), guidance, turn); }
            finally { _at = null; }
            Assert.That(turn.IsExecuting, Is.True, "the turn starts as the tractor drives onto its path");
        }

        /// <summary>The turn driven to its end: stand on the pass it landed on, 64 m before the turn line.</summary>
        public int CompleteAndStand(GuidanceWorkingState guidance, YouTurnWorkingState turn)
        {
            Complete(guidance, turn);
            _x = PassX(guidance.HowManyPathsAway);
            return guidance.HowManyPathsAway;
        }
    }
}
