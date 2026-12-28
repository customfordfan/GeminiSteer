// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// A turn whose last metres lie across its first ones is driven to its end (fork only).
///
/// A turn onto the pass beside, seated back for an obstacle, can come back down across its own
/// entry leg (its end 0.2 m from it, 6 m into the turn). There the nearest point of the path to
/// the tractor was the exit's last one, so the turn was taken as done with the loop still to
/// drive: the tractor was put on the pass beside facing the way it came, 30 m from its end, where
/// no turn fitted, and the job ended (a tester's field, the farm job harness, 4 Dec 2026: a 3 m
/// drill, 34.5 % sown where it had sown 87 %).
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class TurnEndAcrossItsEntryCompletionTests
{
    private ConfigurationStore _config = null!;
    private YouTurnStateMachine _stateMachine = null!;
    private Models.Track.Track _track = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _config = ConfigurationStore.Instance;
        var creation = new YouTurnCreationService(
            NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), _config);
        var pathing = new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, _config);
        _stateMachine = new YouTurnStateMachine(
            creation, pathing, NullLogger<YouTurnStateMachine>.Instance, _config);
        _track = Models.Track.Track.FromABLine("AB", new Vec3(0, -1000, 0), new Vec3(0, 1000, 0));
    }

    // Up its own pass (x = 0) from y = -30 to y = 6, round to the right (radius 5 m) until it heads
    // 204°, and straight back down at that angle until it comes to 0.3 m from where it left: the
    // exit's last metre lies across the entry, 23 m before the turn's arc.
    private static List<Vec3> TurnEndingAcrossItsEntry()
    {
        const double step = 0.5, r = 5.0;
        var path = new List<Vec3>();
        for (double y = -30; y < 6; y += step) path.Add(new Vec3(0, y, 0));
        double endHeading = 204 * Math.PI / 180;
        for (double psi = 0; psi < endHeading; psi += step / r)
            path.Add(new Vec3(r - r * Math.Cos(psi), 6 + r * Math.Sin(psi), psi));
        double e = r - r * Math.Cos(endHeading), n = 6 + r * Math.Sin(endHeading);
        double de = Math.Sin(endHeading), dn = Math.Cos(endHeading);
        while (e > 0.3)
        {
            path.Add(new Vec3(e, n, endHeading));
            e += de * step; n += dn * step;
        }
        for (int i = 0; i < path.Count; i++)
        {
            int a = i + 1 < path.Count ? i : i - 1;
            double h = Math.Atan2(path[a + 1].Easting - path[a].Easting, path[a + 1].Northing - path[a].Northing);
            path[i] = new Vec3(path[i].Easting, path[i].Northing, h);
        }
        return path;
    }

    [Test]
    public void A_turn_ending_across_its_own_entry_is_driven_to_its_last_metres()
    {
        var path = TurnEndingAcrossItsEntry();
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState
        {
            IsEnabled = true, IsTriggered = true, IsExecuting = true,
            TurnPath = path, PreviousDistToTurnEnd = double.MaxValue,
        };
        var ahead = new double[path.Count];
        for (int i = path.Count - 2; i >= 0; i--)
            ahead[i] = ahead[i + 1] + Math.Sqrt(
                Math.Pow(path[i + 1].Easting - path[i].Easting, 2) + Math.Pow(path[i + 1].Northing - path[i].Northing, 2));
        Assert.That(path[^1].Easting, Is.LessThan(0.8), "the turn ends across its own entry");

        for (int i = 0; i < path.Count; i++)
        {
            // The tractor runs 0.25 m right of the path, as a tractor beside its line does.
            double h = path[i].Heading;
            var pos = new Position
            {
                Easting = path[i].Easting + 0.25 * Math.Cos(h), Northing = path[i].Northing - 0.25 * Math.Sin(h),
                Heading = h * 180.0 / Math.PI,
            };
            var ctx = new YouTurnStateMachine.TickContext(pos, _track, null, null,
                UTurnSkipRows: 0, IsSkipWorkedMode: false,
                HeadlandCalculatedWidth: 10.0, HeadlandDistance: 5.0);
            _stateMachine.TickExecutingTurn(in ctx, guidance, turn);
            if (!turn.IsExecuting)
            {
                Assert.That(ahead[i], Is.LessThan(4.5),
                    $"the turn was taken as done at ({path[i].Easting:F1}, {path[i].Northing:F1}) with {ahead[i]:F1} m of it still to drive");
                return;
            }
        }
        Assert.Fail("the turn never completed");
    }

    // Backing up through the state machine (Sourcery on fork #531): reversing, the tractor's heading
    // is not the way it moves, so CheckCompletion takes the nearest point. Backed up along the entry
    // where the exit's last metres lie across it, facing the way the exit runs (south, 24° from it),
    // the nearest point is the entry's: the turn goes on. Taken by the tractor's heading it would be
    // the exit's last point, and the turn would be done with the loop still to drive.
    [Test]
    public void Backing_up_along_the_entry_where_the_exit_crosses_it_the_turn_goes_on()
    {
        var path = TurnEndingAcrossItsEntry();
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, IsReverse = true };
        var turn = new YouTurnWorkingState
        {
            IsEnabled = true, IsTriggered = true, IsExecuting = true,
            TurnPath = path, PreviousDistToTurnEnd = double.MaxValue,
        };
        var end = path[^1];
        var pos = new Position { Easting = 0, Northing = Math.Round(end.Northing * 2) / 2, Heading = 180 };
        Assert.That(YouTurnStateMachine.ComputeRemainingArcLength(path, pos, Math.PI), Is.LessThan(4.0),
            "by the tractor's heading the point is the exit's last metres");
        var ctx = new YouTurnStateMachine.TickContext(pos, _track, null, null,
            UTurnSkipRows: 0, IsSkipWorkedMode: false,
            HeadlandCalculatedWidth: 10.0, HeadlandDistance: 5.0);
        _stateMachine.TickExecutingTurn(in ctx, guidance, turn);
        Assert.That(turn.IsExecuting, Is.True, "backing up on the entry, the turn is not done");
    }

    // Backing up (a K-turn backs out of its arc), the tractor faces against its path: the point it
    // is at is the nearest whatever way the path runs there, as before.
    [Test]
    public void Backing_up_the_nearest_point_is_taken_whatever_way_the_path_runs()
    {
        var path = new List<Vec3>();
        for (double y = 0; y <= 30; y += 0.5) path.Add(new Vec3(0, y, 0));
        var at = new Position { Easting = 0, Northing = 10, Heading = 180 };
        Assert.That(YouTurnStateMachine.ComputeRemainingArcLength(path, at, facingRadians: null), Is.EqualTo(20).Within(0.01));
        // Facing the way the path runs, the same point.
        var facing = new Position { Easting = 0.2, Northing = 10, Heading = 0 };
        Assert.That(YouTurnStateMachine.ComputeRemainingArcLength(path, facing, 0.0), Is.EqualTo(20).Within(0.01));
        // Facing against it all along: no point runs that way, so the nearest one.
        Assert.That(YouTurnStateMachine.ComputeRemainingArcLength(path, at, Math.PI), Is.EqualTo(20).Within(0.01));
    }
}
