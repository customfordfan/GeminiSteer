// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.HandTests;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// A pack of guided hand tests (<see cref="HandTestPack"/>, Docs/HAND_TESTS.md): read as written or refused whole,
/// with the reason in words for the operator. Fork only.
/// </summary>
public class HandTestPackTests
{
    private const string Good = """
        {
          // a comment and a trailing comma are fine: the pack is written by hand
          "format": "agopenweb-hand-tests",
          "version": 1,
          "name": "Example pack",
          "made": "2026-11-30",
          "tests": [
            { "id": 73, "title": "U-turn before a low obstacle", "group": "Simulator", "minutes": 10,
              "where": "A field with a ditch", "future": "ignored",
              "steps": [ { "do": "Tap the Hard cell until it says Low.", "should": "Dark brown dashes." },
                         { "do": "Drive towards the ditch." }, ] },
            { "id": 2, "title": "No group", "steps": [ { "do": "Look" } ] },
          ],
        }
        """;

    [Test]
    public void A_good_pack_is_read_with_its_tests_and_steps()
    {
        var (pack, refusal) = HandTestPack.Parse(Good);
        Assert.That(refusal, Is.Null);
        Assert.That(pack!.Name, Is.EqualTo("Example pack"));
        Assert.That(pack.Made, Is.EqualTo("2026-11-30"));
        Assert.That(pack.Tests.Select(t => t.Id), Is.EqualTo(new[] { 73, 2 }));

        var t = pack.Find(73)!;
        Assert.That((t.Title, t.Group, t.Minutes, t.Where), Is.EqualTo(("U-turn before a low obstacle", "Simulator", 10, "A field with a ditch")));
        Assert.That(t.Steps, Has.Count.EqualTo(2));
        Assert.That(t.Steps[0], Is.EqualTo(new HandTestStep("Tap the Hard cell until it says Low.", "Dark brown dashes.")));
        Assert.That(t.Steps[1].Should, Is.Empty);
        Assert.That(pack.Find(2)!.Group, Is.EqualTo(HandTestPack.OtherGroup));
        Assert.That(pack.Find(99), Is.Null);
    }

    private static string Pack(string tests, int version = 1, string format = HandTestPack.Format) =>
        "{ \"format\": \"" + format + "\", \"version\": " + version + ", \"tests\": [" + tests + "] }";

    private const string OneStep = "\"steps\": [ { \"do\": \"x\" } ]";

    [TestCase("", "empty")]
    [TestCase("not json", "not a hand test pack")]
    [TestCase("[1, 2]", "not a hand test pack")]
    [TestCase("{ \"format\": \"something else\", \"version\": 1, \"tests\": [] }", "format")]
    [TestCase("{ \"format\": \"agopenweb-hand-tests\", \"tests\": [] }", "no version")]
    [TestCase("{ \"format\": \"agopenweb-hand-tests\", \"version\": 1, \"tests\": [] }", "no tests")]
    public void A_file_that_is_not_a_pack_is_refused(string json, string why)
    {
        var (pack, refusal) = HandTestPack.Parse(json);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [Test]
    public void A_pack_made_for_a_newer_app_is_refused_so_no_step_says_the_app_did_what_it_cannot()
    {
        var (pack, refusal) = HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"t\", " + OneStep + " }", version: HandTestPack.Version + 1));
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain("newer AgOpenWeb"));
    }

    [TestCase("{ \"title\": \"t\", " + OneStep + " }", "Test 1 in the pack: no number")]
    [TestCase("{ \"id\": 0, \"title\": \"t\", " + OneStep + " }", "no number from 1 to 99999")]
    [TestCase("{ \"id\": \"5\", \"title\": \"t\", " + OneStep + " }", "no number from 1 to 99999")]
    [TestCase("{ \"id\": 5, " + OneStep + " }", "Test 5: no title")]
    [TestCase("{ \"id\": 5, \"title\": \"  \", " + OneStep + " }", "Test 5: no title")]
    [TestCase("{ \"id\": 5, \"title\": 7, " + OneStep + " }", "Test 5: no title")]
    [TestCase("{ \"id\": 5, \"title\": \"t\" }", "Test 5: no steps")]
    [TestCase("{ \"id\": 5, \"title\": \"t\", \"steps\": [] }", "Test 5: no steps")]
    [TestCase("{ \"id\": 5, \"title\": \"t\", \"steps\": [ { \"should\": \"y\" } ] }", "step 1 says nothing to do")]
    [TestCase("{ \"id\": 5, \"title\": \"t\", \"steps\": [ \"do it\" ] }", "step 1 is not a step")]
    [TestCase("{ \"id\": 5, \"title\": \"t\", \"minutes\": -1, " + OneStep + " }", "minutes are not 0 to 600")]
    [TestCase("{ \"id\": 5, \"title\": \"t\", \"minutes\": \"ten\", " + OneStep + " }", "minutes are not 0 to 600")]
    [TestCase("{ \"id\": 5, \"title\": \"t\", " + OneStep + " }, { \"id\": 5, \"title\": \"u\", " + OneStep + " }", "Two tests are number 5")]
    public void A_test_written_wrong_refuses_the_whole_pack_and_says_which(string tests, string why)
    {
        var (pack, refusal) = HandTestPack.Parse(Pack(tests));
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [Test]
    public void Texts_past_their_limits_and_too_many_steps_or_tests_are_refused()
    {
        string Long(int n) => new string('a', n);
        Assert.That(HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"" + Long(HandTestPack.MaxTitle + 1) + "\", " + OneStep + " }")).Refusal,
            Does.Contain("too long"));
        Assert.That(HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"t\", \"steps\": [ { \"do\": \"" + Long(HandTestPack.MaxText + 1) + "\" } ] }")).Refusal,
            Does.Contain("too much"));
        var steps = string.Join(",", Enumerable.Repeat("{ \"do\": \"x\" }", HandTestPack.MaxSteps + 1));
        Assert.That(HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"t\", \"steps\": [" + steps + "] }")).Refusal,
            Does.Contain("more than 30 steps"));
        var tests = string.Join(",", Enumerable.Range(1, HandTestPack.MaxTests + 1).Select(i => "{ \"id\": " + i + ", \"title\": \"t\", " + OneStep + " }"));
        Assert.That(HandTestPack.Parse(Pack(tests)).Refusal, Does.Contain("more than 200 tests"));
        Assert.That(HandTestPack.Parse(new string(' ', 10) + Long(HandTestPack.MaxBytes)).Refusal, Does.Contain("over 512 kB"));
    }

    // Sourcery on fork #403: the pack's name and date were taken as "" when not text and cut at 200 when longer, where
    // every other text of the pack refuses it; and a line break in a text that is one line wrote lines of its own in
    // the bug report's hand_tests.txt.
    [TestCase("\"name\": 7, ", "The pack's name is not one line of text, or is too long")]
    [TestCase("\"name\": [\"a\"], ", "The pack's name")]
    [TestCase("\"name\": \"Pack\\nResults (last 1 of 1 kept):\", ", "The pack's name")]
    [TestCase("\"made\": 20261130, ", "The pack's date is not one line of text, or is too long")]
    [TestCase("\"made\": \"2026-11-30\\r2026-12-01\", ", "The pack's date")]
    [TestCase("\"name\": \"a\\u2028b\", ", "The pack's name")]
    public void The_packs_name_and_date_are_one_line_of_text_or_the_pack_is_refused(string field, string why)
    {
        var json = Pack("{ \"id\": 1, \"title\": \"t\", " + OneStep + " }").Replace("{ \"format\"", "{ " + field + "\"format\"");
        var (pack, refusal) = HandTestPack.Parse(json);
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain(why));
    }

    [Test]
    public void A_packs_name_or_date_too_long_is_refused_not_cut()
    {
        var name = new string('a', HandTestPack.MaxTitle + 1);
        Assert.That(HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"t\", " + OneStep + " }").Replace("{ \"format\"", "{ \"name\": \"" + name + "\", \"format\"")).Refusal,
            Does.Contain("The pack's name"));
        var (pack, refusal) = HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"t\", " + OneStep + " }").Replace("{ \"format\"", "{ \"name\": \"" + name[1..] + "\", \"format\""));
        Assert.That(refusal, Is.Null);
        Assert.That(pack!.Name, Has.Length.EqualTo(HandTestPack.MaxTitle));
    }

    [TestCase("\"title\": \"a\\nb\"", "no title, or one too long or on more than one line")]
    [TestCase("\"title\": \"t\", \"group\": \"a\\tb\"", "its group is too long or on more than one line")]
    [TestCase("\"title\": \"t\", \"where\": \"a\\r\\nb\"", "its place is too long or on more than one line")]
    public void A_test_s_title_group_or_place_with_a_line_break_refuses_the_pack(string texts, string why)
    {
        var (pack, refusal) = HandTestPack.Parse(Pack("{ \"id\": 5, " + texts + ", " + OneStep + " }"));
        Assert.That(pack, Is.Null);
        Assert.That(refusal, Does.Contain("Test 5: " + why));
    }

    [Test]
    public void A_step_may_still_say_what_to_do_over_several_lines()
    {
        var (pack, refusal) = HandTestPack.Parse(Pack("{ \"id\": 5, \"title\": \"t\", \"steps\": [ { \"do\": \"One\\nTwo\", \"should\": \"A\\nB\" } ] }"));
        Assert.That(refusal, Is.Null);
        Assert.That(pack!.Tests[0].Steps[0].Do, Is.EqualTo("One\nTwo"));
    }

    [Test]
    public void A_test_is_done_the_same_way_with_the_same_steps_and_setup_whatever_its_title()
    {
        HandTest Read(string json) => HandTestPack.Parse(json).Pack!.Tests[0];
        const string Steps = "\"steps\": [ { \"do\": \"a\", \"should\": \"b\" }, { \"do\": \"c\" } ]";
        const string Setup = "\"setup\": { \"field\": \"Eucaliptal\", \"copy\": \"Eucaliptal - tests\", \"job\": \"new\", " +
            "\"obstacles\": [ { \"name\": \"Tree\", \"points\": [[0,0],[5,0],[5,5]], \"level\": \"hard\", \"at\": \"turn\" } ] }";
        var a = Read(Pack("{ \"id\": 5, \"title\": \"t\", " + Steps + ", " + Setup + " }", version: 2));
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 5, \"title\": \"reworded\", \"group\": \"g\", \"minutes\": 9, " + Steps + ", " + Setup + " }", version: 2))), Is.True);
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 5, \"title\": \"t\", " + Steps.Replace("\"b\"", "\"B\"") + ", " + Setup + " }", version: 2))), Is.False, "a step's result");
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 5, \"title\": \"t\", \"steps\": [ { \"do\": \"a\", \"should\": \"b\" } ], " + Setup + " }", version: 2))), Is.False, "a step less");
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 5, \"title\": \"t\", " + Steps + ", " + Setup.Replace("[5,5]", "[5,6]") + " }", version: 2))), Is.False, "an obstacle's corner");
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 5, \"title\": \"t\", " + Steps + ", " + Setup.Replace("\"job\": \"new\", ", "") + " }", version: 2))), Is.False, "the new job");
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 5, \"title\": \"t\", " + Steps + " }", version: 2))), Is.False, "no setup");
        Assert.That(a.DoneAs(Read(Pack("{ \"id\": 6, \"title\": \"t\", " + Steps + ", " + Setup + " }", version: 2))), Is.False, "another number");
    }

    [Test]
    public void The_testers_words_are_kept_as_written_trimmed()
    {
        var (pack, _) = HandTestPack.Parse(Pack("{ \"id\": 1, \"title\": \"  Viragem antes da vala <b>  \", \"steps\": [ { \"do\": \" Toca em \\\"Low\\\" + OK \" } ] }"));
        Assert.That(pack!.Tests[0].Title, Is.EqualTo("Viragem antes da vala <b>"));
        Assert.That(pack.Tests[0].Steps[0].Do, Is.EqualTo("Toca em \"Low\" + OK"));
    }
}
