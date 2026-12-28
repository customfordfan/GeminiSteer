// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.HandTests;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// What the app prepares for a hand test (pack version 2, <see cref="HandTestSetup"/>, Docs/HAND_TESTS.md): read as
/// written, or the whole pack refused with the reason. Fork only.
/// </summary>
public class HandTestSetupTests
{
    private static (HandTestPack? Pack, string? Refusal) Parse(string setup, int version = 2) =>
        HandTestPack.Parse("{ \"format\": \"agopenweb-hand-tests\", \"version\": " + version
            + ", \"tests\": [ { \"id\": 9, \"title\": \"t\", \"steps\": [ { \"do\": \"x\" } ], \"setup\": " + setup + " } ] }");

    private static HandTestSetup Read(string setup)
    {
        var (pack, refusal) = Parse(setup);
        Assert.That(refusal, Is.Null);
        return pack!.Tests[0].Setup!;
    }

    [Test]
    public void A_full_setup_is_read_with_its_copy_obstacles_and_tracks()
    {
        var s = Read("""
            { "needs": ["simulator"], "vehicle": "Puma", "tool": "Boom 8 m",
              "field": "Eucaliptal", "copy": "Eucaliptal - tests", "track": "Tight curve",
              "obstacles": [
                { "name": "Ditch", "points": [[-420,200],[-380,200],[-380,204],[-420,204]], "level": "low", "at": "turn" },
                { "name": "Tree", "circle": [-400, 320, 6], "at": "goRound" },
                { "points": [[0,0],[5,0],[5,5]] } ],
              "tracks": [ { "name": "Tight curve", "points": [[-430,220],[-380,240],[-350,250]] },
                          { "name": "Straight", "points": [[0,0],[0,100]] } ] }
            """);
        Assert.That(s.Needs, Is.EqualTo(new[] { HandTestNeed.Simulator }));
        Assert.That((s.Vehicle, s.Tool, s.Field, s.Copy, s.Track),
            Is.EqualTo(("Puma", "Boom 8 m", "Eucaliptal", "Eucaliptal - tests", "Tight curve")));
        Assert.That(s.FieldToOpen, Is.EqualTo("Eucaliptal - tests"));
        Assert.That(s.OpensNothing, Is.False);

        Assert.That(s.Obstacles, Has.Count.EqualTo(3));
        var ditch = s.Obstacles[0];
        Assert.That((ditch.Name, ditch.Level, ditch.At, ditch.Circle), Is.EqualTo(("Ditch", ObstacleLevel.Low, ObstacleAction.Turn, (ObstacleCircle?)null)));
        Assert.That(ditch.Points, Has.Count.EqualTo(4));
        Assert.That(ditch.Points[1], Is.EqualTo((-380.0, 200.0)));
        var tree = s.Obstacles[1];
        Assert.That(tree.Circle, Is.EqualTo(new ObstacleCircle(-400, 320, 6)));
        Assert.That((tree.Level, tree.At), Is.EqualTo((ObstacleLevel.Hard, ObstacleAction.GoRound)), "hard by definition");
        Assert.That(tree.Points, Is.Empty);
        Assert.That((s.Obstacles[2].Name, s.Obstacles[2].At), Is.EqualTo(("Obstacle 3", ObstacleAction.Turn)), "named by its place, U-turn by definition");

        Assert.That(s.Tracks.Select(t => (t.Name, t.Points.Count)), Is.EqualTo(new[] { ("Tight curve", 3), ("Straight", 2) }));
    }

    [Test]
    public void A_setup_that_only_checks_what_the_test_needs_opens_nothing()
    {
        var s = Read("""{ "needs": ["realGps", "rtk", "rtk"] }""");
        Assert.That(s.Needs, Is.EqualTo(new[] { HandTestNeed.RealGps, HandTestNeed.Rtk }), "each need once");
        Assert.That(s.OpensNothing, Is.True);
        Assert.That(s.FieldToOpen, Is.Empty);
        Assert.That(Read("""{ "field": "Eucaliptal" }""").FieldToOpen, Is.EqualTo("Eucaliptal"));
    }

    [Test]
    public void A_test_with_no_setup_has_none()
    {
        var (pack, _) = HandTestPack.Parse("""{ "format": "agopenweb-hand-tests", "version": 2, "tests": [ { "id": 1, "title": "t", "steps": [ { "do": "x" } ], "setup": null } ] }""");
        Assert.That(pack!.Tests[0].Setup, Is.Null);
    }

    [Test]
    public void A_setup_in_a_version_1_pack_is_refused_so_an_older_pack_never_changes_the_app()
    {
        var (pack, refusal) = Parse("""{ "field": "Eucaliptal" }""", version: 1);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain("Test 9: a setup needs a version 2 pack"));
    }

    [TestCase("[]", "its setup is not a setup")]
    [TestCase("""{ "needs": "simulator" }""", "needs are not a list")]
    [TestCase("""{ "needs": ["autosteer"] }""", "needs something this app does not know")]
    [TestCase("""{ "needs": ["simulator", "rtk"] }""", "the simulator and a real receiver at once")]
    [TestCase("""{ "vehicle": 3 }""", "vehicle profile name is not a name")]
    [TestCase("""{ "tool": "a\tb" }""", "tool profile name is not a name")]
    [TestCase("""{ "field": "a|b" }""", "field is not a field name")]
    [TestCase("""{ "field": "a/b" }""", "field is not a field name")]
    [TestCase("""{ "field": ".." }""", "field is not a field name")]
    [TestCase("""{ "copy": "Copy" }""", "a copy needs the field it is made from")]
    [TestCase("""{ "field": "Eucaliptal", "copy": "eucaliptal" }""", "its copy has the field's own name")]
    [TestCase("""{ "track": "AB" }""", "a track needs a field")]
    [TestCase("""{ "field": "F", "obstacles": [ { "points": [[0,0],[1,0],[1,1]] } ] }""", "drawn only in a copy")]
    [TestCase("""{ "field": "F", "tracks": [ { "name": "L", "points": [[0,0],[1,0]] } ] }""", "drawn only in a copy")]
    public void A_setup_written_wrong_refuses_the_pack_and_says_why(string setup, string why)
    {
        var (pack, refusal) = Parse(setup);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.StartWith("Test 9: "));
        Assert.That(refusal, Does.Contain(why));
    }

    private const string Copy = "\"field\": \"F\", \"copy\": \"F - tests\", ";

    [TestCase("\"obstacles\": {}", "obstacles are not a list")]
    [TestCase("\"obstacles\": [ 1 ]", "obstacle 1 is not an obstacle")]
    [TestCase("\"obstacles\": [ { } ]", "obstacle 1 needs its points or a circle")]
    [TestCase("\"obstacles\": [ { \"points\": [[0,0],[1,0],[1,1]], \"circle\": [0,0,5] } ]", "obstacle 1 needs its points or a circle")]
    [TestCase("\"obstacles\": [ { \"points\": [[0,0],[1,0]] } ]", "obstacle 1 needs 3 to 500 points")]
    [TestCase("\"obstacles\": [ { \"points\": [[0,0],[1,0],[1,\"x\"]] } ]", "obstacle 1 needs 3 to 500 points")]
    [TestCase("\"obstacles\": [ { \"points\": [[0,0],[1,0],[1,60000]] } ]", "obstacle 1 needs 3 to 500 points")]
    [TestCase("\"obstacles\": [ { \"circle\": [0,0] } ]", "obstacle 1 has a circle that is not")]
    [TestCase("\"obstacles\": [ { \"circle\": [0,0,0.1] } ]", "obstacle 1 has a circle that is not")]
    [TestCase("\"obstacles\": [ { \"circle\": [0,0,5], \"level\": \"deep\" } ]", "obstacle 1 has a level that is not soft, low or hard")]
    [TestCase("\"obstacles\": [ { \"circle\": [0,0,5], \"at\": \"jump\" } ]", "obstacle 1 says what to do at it")]
    [TestCase("\"tracks\": {}", "tracks are not a list")]
    [TestCase("\"tracks\": [ { \"points\": [[0,0],[1,0]] } ]", "track 1 has no name")]
    [TestCase("\"tracks\": [ { \"name\": \"L\", \"points\": [[0,0]] } ]", "track L needs 2 to 2000 points")]
    [TestCase("\"tracks\": [ { \"name\": \"L\", \"points\": [[0,0],[1,0]] }, { \"name\": \"L\", \"points\": [[0,0],[1,0]] } ]", "two tracks are named L")]
    public void An_obstacle_or_track_written_wrong_refuses_the_pack_and_says_which(string part, string why)
    {
        var (pack, refusal) = Parse("{ " + Copy + part + " }");
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [TestCase("""{ "field": "F", "finish": [0, 0, 90] }""", "its setup asks for something this AgOpenWeb does not do (finish)")]
    [TestCase("""{ "field": "F", "copy": "F - tests", "obstacles": [ { "circle": [0,0,5], "depth": 2 } ] }""", "obstacle 1 asks for something this AgOpenWeb does not do (depth)")]
    [TestCase("""{ "field": "F", "copy": "F - tests", "tracks": [ { "name": "L", "points": [[0,0],[1,0]], "closed": true } ] }""", "track L asks for something this AgOpenWeb does not do (closed)")]
    public void Something_to_prepare_this_app_does_not_know_refuses_the_pack_so_no_step_says_it_was_done(string setup, string why)
    {
        var (pack, refusal) = Parse(setup);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [Test]
    public void The_simulator_s_start_is_a_place_in_the_field_and_the_way_it_faces()
    {
        var s = Read("""{ "needs": ["simulator"], "field": "F", "start": [-400.5, 120, 360] }""");
        Assert.That(s.Start, Is.EqualTo(new HandTestStart(-400.5, 120, 0)), "360 is north");
        Assert.That(s.OpensNothing, Is.False);
        Assert.That(Read("""{ "needs": ["simulator"], "field": "F", "start": [0, 0, 271.5] }""").Start!.Value.Heading, Is.EqualTo(271.5));
        Assert.That(Read("""{ "field": "F" }""").Start, Is.Null);
    }

    [TestCase("""{ "needs": ["simulator"], "field": "F", "start": [0, 0] }""", "its start is not [east, north, heading]")]
    [TestCase("""{ "needs": ["simulator"], "field": "F", "start": [0, 0, -1] }""", "its start is not [east, north, heading]")]
    [TestCase("""{ "needs": ["simulator"], "field": "F", "start": [0, 0, 361] }""", "its start is not [east, north, heading]")]
    [TestCase("""{ "needs": ["simulator"], "field": "F", "start": [0, 60000, 0] }""", "its start is not [east, north, heading]")]
    [TestCase("""{ "needs": ["simulator"], "start": [0, 0, 0] }""", "a start needs a field")]
    [TestCase("""{ "field": "F", "start": [0, 0, 0] }""", "a start is for the simulator")]
    [TestCase("""{ "needs": ["rtk"], "field": "F", "start": [0, 0, 0] }""", "a start is for the simulator")]
    public void A_start_written_wrong_or_without_the_simulator_refuses_the_pack(string setup, string why)
    {
        var (pack, refusal) = Parse(setup);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [Test]
    public void A_new_job_and_the_U_turn_skip_are_read_in_a_copy_and_none_without_them()
    {
        var s = Read("{ " + Copy + "\"job\": \"new\", \"skip\": { \"mode\": \"ignoreWorked\", \"rows\": 2 } }");
        Assert.That(s.NewJob, Is.True);
        Assert.That(s.Skip, Is.EqualTo(new HandTestSkip(HandTestSkipMode.IgnoreWorked, 2)));
        Assert.That((s.Skip!.Value.ModeName, s.Skip.Value.Text), Is.EqualTo(("ignoreWorked", "Ignore worked tracks with 2 rows")));
        Assert.That(Read("{ " + Copy + "\"skip\": { \"mode\": \"normal\", \"rows\": 0 } }").Skip,
            Is.EqualTo(new HandTestSkip(HandTestSkipMode.Normal, 0)), "normal may skip no row");
        Assert.That(Read("{ " + Copy + "\"skip\": { \"mode\": \"alternative\", \"rows\": 1 } }").Skip!.Value.Text,
            Is.EqualTo("Alternative with 1 row"));
        var none = Read("{ " + Copy.TrimEnd(',', ' ') + " }");
        Assert.That((none.NewJob, none.Skip), Is.EqualTo((false, (HandTestSkip?)null)));
    }

    [TestCase("\"job\": \"old\"", "its job is not \"new\"")]
    [TestCase("\"job\": true", "its job is not \"new\"")]
    [TestCase("\"skip\": 1", "its skip is not {mode, rows}")]
    [TestCase("\"skip\": { \"mode\": \"snake\", \"rows\": 1 }", "its skip is not {mode, rows}")]
    [TestCase("\"skip\": { \"mode\": \"normal\" }", "its skip is not {mode, rows}")]
    [TestCase("\"skip\": { \"mode\": \"normal\", \"rows\": 10 }", "its skip is not {mode, rows}")]
    [TestCase("\"skip\": { \"mode\": \"normal\", \"rows\": 1.5 }", "its skip is not {mode, rows}")]
    [TestCase("\"skip\": { \"mode\": \"alternative\", \"rows\": 0 }", "its skip mode skips at least 1 row")]
    [TestCase("\"skip\": { \"mode\": \"ignoreWorked\", \"rows\": 0 }", "its skip mode skips at least 1 row")]
    [TestCase("\"skip\": { \"mode\": \"normal\", \"rows\": 1, \"side\": \"left\" }", "its skip asks for something this AgOpenWeb does not do (side)")]
    public void A_job_or_skip_written_wrong_refuses_the_pack_and_says_why(string part, string why)
    {
        var (pack, refusal) = Parse("{ " + Copy + part + " }");
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.StartWith("Test 9: "));
        Assert.That(refusal, Does.Contain(why));
    }

    [TestCase("""{ "field": "F", "job": "new" }""", "a new job is started only in a copy of the field")]
    [TestCase("""{ "job": "new" }""", "a new job is started only in a copy of the field")]
    [TestCase("""{ "field": "F", "skip": { "mode": "normal", "rows": 1 } }""", "the U-turn skip is set only in a copy of the field")]
    public void A_new_job_or_a_skip_outside_a_copy_refuses_the_pack_so_the_field_itself_is_never_changed(string setup, string why)
    {
        var (pack, refusal) = Parse(setup);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [Test]
    public void Too_many_obstacles_or_tracks_are_refused()
    {
        var obstacles = string.Join(",", Enumerable.Repeat("{ \"circle\": [0,0,5] }", HandTestSetup.MaxObstacles + 1));
        Assert.That(Parse("{ " + Copy + "\"obstacles\": [" + obstacles + "] }").Refusal, Does.Contain("more than 20 obstacles"));
        var tracks = string.Join(",", Enumerable.Range(1, HandTestSetup.MaxTracks + 1).Select(i => "{ \"name\": \"L" + i + "\", \"points\": [[0,0],[1,0]] }"));
        Assert.That(Parse("{ " + Copy + "\"tracks\": [" + tracks + "] }").Refusal, Does.Contain("more than 10 tracks"));
    }
}
