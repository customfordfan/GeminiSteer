// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgOpenWeb.Models.HandTests;

/// <summary>One step of a hand test: what the operator does, and what should happen.</summary>
public sealed record HandTestStep(string Do, string Should);

/// <summary>
/// A test the operator does by hand (on the tractor, a bench or the simulator), guided step by step: its number
/// (the tester's own, kept for good on his list of tests), title, the machine or place it is done on (the list's
/// group), the minutes it takes, a line on where (field, vehicle, implement) and its steps; from pack version 2, what
/// the app prepares for it (<see cref="Setup"/>).
/// </summary>
public sealed record HandTest(int Id, string Title, string Group, int Minutes, string Where, IReadOnlyList<HandTestStep> Steps)
{
    /// <summary>What the app prepares for the test, or null: the operator sets everything himself.</summary>
    public HandTestSetup? Setup { get; init; }

    /// <summary>
    /// Whether <paramref name="other"/> is done the same way: the same number, steps (their words, in order) and setup.
    /// Its title, group, minutes and place may differ: the marks said of each step still hold.
    /// </summary>
    public bool DoneAs(HandTest other)
    {
        if (Id != other.Id || Steps.Count != other.Steps.Count) return false;
        for (int i = 0; i < Steps.Count; i++)
            if (Steps[i] != other.Steps[i]) return false;
        return Setup is null ? other.Setup is null : other.Setup is not null && Setup.SameAs(other.Setup);
    }
}

/// <summary>
/// A pack of hand tests (fork only): the tester's list of tests still to do, written as a JSON file for the
/// app to guide him through them (Docs/HAND_TESTS.md). The pack is his data, like a field: it is loaded from a
/// file into the data folder (<c>HandTests/pack.json</c>) and never ships with the app.
/// <para>
/// Version 1 has words only: the app shows each step and records what the operator says of it; it changes
/// nothing in the app. Version 2 adds what the app prepares for a test (<see cref="HandTestSetup"/>). A pack of a
/// version newer than the app's is refused, so no step tells the operator the app did something it did not.
/// </para>
/// </summary>
public sealed record HandTestPack(string Name, string Made, IReadOnlyList<HandTest> Tests)
{
    /// <summary>The <c>format</c> a pack file states.</summary>
    public const string Format = "agopenweb-hand-tests";

    /// <summary>The newest pack version this app reads.</summary>
    public const int Version = 2;

    /// <summary>The most a pack may be, in bytes (it travels as one web command, at most 1 MB).</summary>
    public const int MaxBytes = 512 * 1024;

    public const int MaxTests = 200;
    public const int MaxSteps = 30;
    public const int MaxTitle = 200;
    public const int MaxGroup = 80;
    public const int MaxText = 2000;

    /// <summary>The group of a test that names none.</summary>
    public const string OtherGroup = "Other";

    /// <summary>The test with this number, or null.</summary>
    public HandTest? Find(int id)
    {
        foreach (var t in Tests) if (t.Id == id) return t;
        return null;
    }

    /// <summary>
    /// Read a pack file. Returns the pack, or why it is refused (in words for the operator). Fields it does not
    /// know are left alone; a field it knows with the wrong kind of value, a test without steps, two tests with
    /// one number, text past its limit or a line break in a text that is one line (the pack's name and date, a test's
    /// title, group and place) refuse the whole pack, so a pack is used as it was written or not at all.
    /// </summary>
    public static (HandTestPack? Pack, string? Refusal) Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, "The file is empty");
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            return (null, string.Create(CultureInfo.InvariantCulture, $"The file is over {MaxBytes / 1024} kB"));
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 16,
            });
            return Read(doc.RootElement);
        }
        catch (JsonException ex)
        {
            return (null, "The file is not a hand test pack: " + ex.Message);
        }
    }

    private static (HandTestPack?, string?) Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return (null, "The file is not a hand test pack");
        if (Str(root, "format") != Format) return (null, "The file is not a hand test pack (format)");
        if (!root.TryGetProperty("version", out var ver) || ver.ValueKind != JsonValueKind.Number
            || !ver.TryGetInt32(out var version) || version < 1)
            return (null, "The pack has no version");
        if (version > Version)
            return (null, string.Create(CultureInfo.InvariantCulture,
                $"The pack is version {version}, made for a newer AgOpenWeb (this one reads version {Version})"));

        if (!root.TryGetProperty("tests", out var tests) || tests.ValueKind != JsonValueKind.Array)
            return (null, "The pack has no tests");
        if (tests.GetArrayLength() == 0) return (null, "The pack has no tests");
        if (tests.GetArrayLength() > MaxTests)
            return (null, string.Create(CultureInfo.InvariantCulture, $"The pack has more than {MaxTests} tests"));

        if (!Text(root, "name", MaxTitle, required: false, out var name, oneLine: true))
            return (null, "The pack's name is not one line of text, or is too long");
        if (!Text(root, "made", MaxTitle, required: false, out var made, oneLine: true))
            return (null, "The pack's date is not one line of text, or is too long");

        var list = new List<HandTest>();
        var ids = new HashSet<int>();
        foreach (var t in tests.EnumerateArray())
        {
            var (test, refusal) = ReadTest(t, list.Count + 1, version);
            if (test is null) return (null, refusal);
            if (!ids.Add(test.Id))
                return (null, string.Create(CultureInfo.InvariantCulture, $"Two tests are number {test.Id}"));
            list.Add(test);
        }
        return (new HandTestPack(name, made, list), null);
    }

    private static (HandTest?, string?) ReadTest(JsonElement t, int position, int version)
    {
        string At(string what) => string.Create(CultureInfo.InvariantCulture, $"Test {position} in the pack: {what}");
        if (t.ValueKind != JsonValueKind.Object) return (null, At("not a test"));
        if (!t.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number
            || !idEl.TryGetInt32(out var id) || id < 1 || id > 99999)
            return (null, At("no number from 1 to 99999"));
        string Of(string what) => string.Create(CultureInfo.InvariantCulture, $"Test {id}: {what}");

        if (!Text(t, "title", MaxTitle, required: true, out var title, oneLine: true))
            return (null, Of("no title, or one too long or on more than one line"));
        if (!Text(t, "group", MaxGroup, required: false, out var group, oneLine: true))
            return (null, Of("its group is too long or on more than one line"));
        if (!Text(t, "where", MaxTitle, required: false, out var where, oneLine: true))
            return (null, Of("its place is too long or on more than one line"));
        int minutes = 0;
        if (t.TryGetProperty("minutes", out var m)
            && (m.ValueKind != JsonValueKind.Number || !m.TryGetInt32(out minutes) || minutes < 0 || minutes > 600))
            return (null, Of("its minutes are not 0 to 600"));

        if (!t.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() == 0)
            return (null, Of("no steps"));
        if (steps.GetArrayLength() > MaxSteps)
            return (null, Of(string.Create(CultureInfo.InvariantCulture, $"more than {MaxSteps} steps")));
        var list = new List<HandTestStep>();
        foreach (var s in steps.EnumerateArray())
        {
            int n = list.Count + 1;
            if (s.ValueKind != JsonValueKind.Object) return (null, Of(string.Create(CultureInfo.InvariantCulture, $"step {n} is not a step")));
            if (!Text(s, "do", MaxText, required: true, out var todo))
                return (null, Of(string.Create(CultureInfo.InvariantCulture, $"step {n} says nothing to do, or too much")));
            if (!Text(s, "should", MaxText, required: false, out var should))
                return (null, Of(string.Create(CultureInfo.InvariantCulture, $"step {n}'s result is too long")));
            list.Add(new HandTestStep(todo, should));
        }
        HandTestSetup? setup = null;
        if (t.TryGetProperty("setup", out var se) && se.ValueKind != JsonValueKind.Null)
        {
            if (version < 2) return (null, Of("a setup needs a version 2 pack"));
            var (read, why) = HandTestSetup.Read(se);
            if (read is null) return (null, Of(why!));
            setup = read;
        }
        return (new HandTest(id, title, group.Length == 0 ? OtherGroup : group, minutes, where, list) { Setup = setup }, null);
    }

    // A text field: absent is "" (refused when required), a value that is not text is refused, as is one past the limit
    // and, for a text that is one line, one with a line break or another control character in it: it is written as one
    // line of the bug report's hand_tests.txt, and a line break there would start a line of its own.
    private static bool Text(JsonElement o, string name, int max, bool required, out string value, bool oneLine = false)
    {
        value = "";
        if (!o.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return !required;
        if (el.ValueKind != JsonValueKind.String) return false;
        value = (el.GetString() ?? "").Trim();
        if (value.Length > max) return false;
        if (oneLine && !IsOneLine(value)) return false;
        return !required || value.Length > 0;
    }

    /// <summary>No line break (CR, LF, the Unicode line and paragraph separators) or other control character in it.</summary>
    public static bool IsOneLine(string s)
    {
        foreach (char c in s)
            if (char.IsControl(c) || c is '\u2028' or '\u2029') return false;
        return true;
    }

    private static string Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "").Trim() : "";
}
