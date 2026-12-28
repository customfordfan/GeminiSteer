// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.RestorePoints;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// A restore point's manifest and the differences shown before one is put back (<see cref="RestorePoint"/>, fork only):
/// the manifest is read back as written, every field checked, a later version refused, and it may only name the
/// settings file and the profiles; passwords are never shown.
/// </summary>
[TestFixture]
public class RestorePointTests
{
    private static readonly string Hash = new('a', 64);

    private static RestorePointInfo Point(params string[] paths) =>
        new("20261219-163000-byHand", RestorePointKind.ByHand, new DateTimeOffset(2026, 12, 19, 16, 30, 0, TimeSpan.Zero),
            "Maxxum 135", "Gaspardo Diretta", paths.Select(p => new RestorePointFile(p, Hash, 12)).ToList());

    [Test]
    public void A_manifest_is_read_back_as_it_was_written()
    {
        var p = Point("appsettings.json", "Vehicles/Maxxum 135.json", "Vehicles/Maxxum 135.AutoSteer.json",
            "Tools/Gaspardo Diretta.json", "NtripProfiles/rtk.json");
        var back = RestorePoint.FromJson(RestorePoint.ToJson(p), p.Id, out var why);
        Assert.That(why, Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(back!.Kind, Is.EqualTo(RestorePointKind.ByHand));
            Assert.That(back.When, Is.EqualTo(p.When));
            Assert.That(back.Vehicle, Is.EqualTo("Maxxum 135"));
            Assert.That(back.Tool, Is.EqualTo("Gaspardo Diretta"));
            Assert.That(back.Files, Is.EqualTo(p.Files));
            Assert.That(back.Automatic, Is.False);
        });
    }

    [Test]
    public void Every_kind_has_a_key_that_reads_back_and_the_automatic_ones_are_marked()
    {
        foreach (var kind in Enum.GetValues<RestorePointKind>())
            Assert.That(RestorePoint.KindOf(RestorePoint.KeyOf(kind)), Is.EqualTo(kind));
        Assert.Multiple(() =>
        {
            Assert.That(RestorePoint.IsAutomatic(RestorePointKind.Daily), Is.True);
            Assert.That(RestorePoint.IsAutomatic(RestorePointKind.BeforeSteerWizard), Is.True);
            Assert.That(RestorePoint.IsAutomatic(RestorePointKind.BeforeReset), Is.True);
            Assert.That(RestorePoint.IsAutomatic(RestorePointKind.BeforeRestore), Is.True);
            Assert.That(RestorePoint.IsAutomatic(RestorePointKind.ByHand), Is.False);
            Assert.That(RestorePoint.IsAutomatic(RestorePointKind.Installer), Is.False);
        });
    }

    [TestCase("../appsettings.json")]
    [TestCase("Vehicles/../../x.json")]
    [TestCase("Fields/Couto/field.geojson")]
    [TestCase("Vehicles/a/b.json")]
    [TestCase("/etc/passwd")]
    [TestCase("Vehicles/x.txt")]
    [TestCase("InstallerLock.json")]
    [TestCase("Vehicles\\x.json")]
    public void A_manifest_naming_a_file_a_restore_point_does_not_hold_is_refused(string path)
    {
        Assert.That(RestorePoint.IsHeldPath(path), Is.False);
        Assert.That(RestorePoint.FromJson(RestorePoint.ToJson(Point(path)), "x", out var why), Is.Null);
        Assert.That(why, Does.Contain("does not hold"));
    }

    [Test]
    public void A_manifest_of_a_later_version_or_naming_a_file_twice_is_refused()
    {
        var text = RestorePoint.ToJson(Point("appsettings.json")).Replace("\"version\": 1", "\"version\": 2");
        Assert.That(RestorePoint.FromJson(text, "x", out var why), Is.Null);
        Assert.That(why, Does.Contain("later version"));
        Assert.That(RestorePoint.FromJson(RestorePoint.ToJson(Point("Tools/A.json", "Tools/a.json")), "x", out why), Is.Null);
        Assert.That(why, Does.Contain("twice"));
        Assert.That(RestorePoint.FromJson("{ not json", "x", out why), Is.Null);
        Assert.That(RestorePoint.FromJson("""{ "format": "something else" }""", "x", out why), Is.Null);
    }

    [TestCase("20261219-163000-daily", true)]
    [TestCase("installer", true)]
    [TestCase("../installer", false)]
    [TestCase("a b", false)]
    [TestCase("", false)]
    [TestCase("20261219-163000-daily.new", false)]
    public void Only_plain_names_are_restore_point_ids(string id, bool good) =>
        Assert.That(RestorePoint.IsGoodId(id), Is.EqualTo(good));

    [Test]
    public void Each_file_is_named_on_the_page_by_what_it_holds()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RestorePoint.Label("appsettings.json"), Is.EqualTo("Settings"));
            Assert.That(RestorePoint.Label("Vehicles/Puma 180.json"), Is.EqualTo("Vehicle Puma 180"));
            Assert.That(RestorePoint.Label("Vehicles/Puma 180.AutoSteer.json"), Is.EqualTo("AutoSteer Puma 180"));
            Assert.That(RestorePoint.Label("Tools/Barra pulverizador.json"), Is.EqualTo("Tool Barra pulverizador"));
            Assert.That(RestorePoint.Label("NtripProfiles/rtk.json"), Is.EqualTo("NTRIP rtk"));
        });
    }

    [Test]
    public void The_differences_name_each_setting_changed_and_never_show_a_password()
    {
        var rows = new List<SettingDifference>();
        int left = RestorePoint.AddDifferences(rows, "NtripProfiles/rtk.json",
            """{ "Host": "rtk2go.com", "Password": "now", "Mounts": [ { "Name": "A" } ] }""",
            """{ "Host": "caster.example", "Password": "then", "Mounts": [ { "Name": "B" } ], "Port": 2101 }""", 300);
        Assert.Multiple(() =>
        {
            Assert.That(left, Is.Zero);
            Assert.That(rows, Does.Contain(new SettingDifference("NTRIP rtk", "Host", "rtk2go.com", "caster.example")));
            Assert.That(rows, Does.Contain(new SettingDifference("NTRIP rtk", "Password", "(hidden)", "(hidden, differs)")));
            Assert.That(rows, Does.Contain(new SettingDifference("NTRIP rtk", "Mounts[0].Name", "A", "B")));
            Assert.That(rows, Does.Contain(new SettingDifference("NTRIP rtk", "Port", "not there", "2101")));
            Assert.That(rows.Select(r => r.Now + r.Then), Has.None.Contains("now").And.None.Contains("then"));
        });
    }

    [Test]
    public void A_file_only_now_or_only_in_the_copy_is_one_row_and_the_rows_stop_at_the_most()
    {
        var rows = new List<SettingDifference>();
        RestorePoint.AddDifferences(rows, "Tools/Sprayer.json", "{}", null, 300);
        RestorePoint.AddDifferences(rows, "Tools/Drill.json", null, "{}", 300);
        RestorePoint.AddDifferences(rows, "Tools/Same.json", "{\"a\":1}", "{\"a\":1}", 300);
        Assert.That(rows, Is.EqualTo(new[]
        {
            new SettingDifference("Tool Sprayer", "", "made since", "left as it is"),
            new SettingDifference("Tool Drill", "", "not there now", "put back"),
        }));

        var many = new List<SettingDifference>();
        string now = "{" + string.Join(",", Enumerable.Range(0, 10).Select(i => $"\"k{i}\": {i}")) + "}";
        string then = "{" + string.Join(",", Enumerable.Range(0, 10).Select(i => $"\"k{i}\": {i + 1}")) + "}";
        Assert.That(RestorePoint.AddDifferences(many, "Tools/Drill.json", now, then, 4), Is.EqualTo(6));
        Assert.That(many, Has.Count.EqualTo(4));

        var cut = new List<SettingDifference>();
        RestorePoint.AddDifferences(cut, "appsettings.json", "{\"a\":\"" + new string('x', 200) + "\"}", "{\"a\":\"y\"}", 300);
        Assert.That(cut[0].Now, Has.Length.EqualTo(RestorePoint.MaxValueText).And.EndsWith("…"));
    }
}
