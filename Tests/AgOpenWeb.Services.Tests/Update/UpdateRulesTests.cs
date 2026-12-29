// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using AgOpenWeb.Services.Update;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Update;

[TestFixture]
public class UpdateRulesTests
{
    private string _dir = "";

    [SetUp] public void SetUp() { _dir = Path.Combine(Path.GetTempPath(), "upd-rules-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_dir); }
    [TearDown] public void TearDown() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string MakeZip(params (string name, string text)[] files)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in files)
        {
            var e = z.CreateEntry(name);
            using var w = new StreamWriter(e.Open());
            w.Write(text);
        }
        return path;
    }

    [Test]
    public void The_commit_is_read_from_the_version_text_and_a_dirty_mark_is_left_off()
    {
        Assert.That(UpdateRules.CommitOf("26.7.1+9af23a4"), Is.EqualTo("9af23a4"));
        Assert.That(UpdateRules.CommitOf("26.7.1+9AF23A4-dirty"), Is.EqualTo("9af23a4"));
        Assert.That(UpdateRules.CommitOf("26.7.1"), Is.EqualTo(""));
        Assert.That(UpdateRules.CommitOf("26.7.1+zzzzzzz"), Is.EqualTo(""));
        Assert.That(UpdateRules.CommitOf(null), Is.EqualTo(""));
    }

    [Test]
    public void A_short_commit_is_the_same_as_its_long_form_and_nothing_shorter_than_seven_counts()
    {
        Assert.That(UpdateRules.SameCommit("9af23a4", "9af23a4c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f60"), Is.True);
        Assert.That(UpdateRules.SameCommit("9af23a4", "bc79b90c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f60"), Is.False);
        Assert.That(UpdateRules.SameCommit("9af", "9af23a4"), Is.False);
    }

    [TestCase("identical", UpdateRelation.Same)]
    [TestCase("ahead", UpdateRelation.Newer)]
    [TestCase("behind", UpdateRelation.Older)]
    [TestCase("diverged", UpdateRelation.Different)]
    [TestCase(null, UpdateRelation.Different)]
    public void GitHubs_comparison_is_read_from_the_release_s_side(string? status, UpdateRelation expected) =>
        Assert.That(UpdateRules.FromCompareStatus(status), Is.EqualTo(expected));

    private static string ReleaseJson(string digest = "sha256:" + "ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12",
        string url = "https://github.com/x/y/releases/download/beta/agopenweb-win-x64.zip") =>
        "{\"tag_name\":\"beta\",\"name\":\"Beta Build\",\"published_at\":\"2026-12-17T22:45:54Z\",\"assets\":[" +
        "{\"name\":\"agopenweb-android.apk\",\"browser_download_url\":\"https://x/a.apk\",\"digest\":\"sha256:00\",\"size\":5}," +
        "{\"name\":\"agopenweb-win-x64.zip\",\"browser_download_url\":\"" + url + "\",\"digest\":\"" + digest + "\",\"size\":123}]}";

    [Test]
    public void A_release_gives_its_windows_file_with_its_fingerprint()
    {
        var r = UpdateRules.ParseRelease(ReleaseJson(), "9af23a4");
        Assert.That(r, Is.Not.Null);
        Assert.That(r!.AssetSize, Is.EqualTo(123));
        Assert.That(r.Sha256, Has.Length.EqualTo(64));
        Assert.That(r.Commit, Is.EqualTo("9af23a4"));
    }

    [Test]
    public void A_release_with_no_fingerprint_or_no_https_link_is_never_offered()
    {
        Assert.That(UpdateRules.ParseRelease(ReleaseJson(digest: ""), "c"), Is.Null);
        Assert.That(UpdateRules.ParseRelease(ReleaseJson(digest: "sha256:12"), "c"), Is.Null);
        Assert.That(UpdateRules.ParseRelease(ReleaseJson(url: "http://github.com/a.zip"), "c"), Is.Null);
        Assert.That(UpdateRules.ParseRelease("{\"assets\":[]}", "c"), Is.Null);
        Assert.That(UpdateRules.ParseRelease("not json", "c"), Is.Null);
    }

    [Test]
    public void The_zip_s_own_folder_is_taken_off_and_the_program_must_be_in_it()
    {
        var zip = MakeZip(("agopenweb-win-x64/AgOpenWeb.Desktop.exe", "exe"), ("agopenweb-win-x64/GPS_Out/README.txt", "r"));
        var into = Path.Combine(_dir, "staged");
        Assert.That(UpdateRules.Unpack(zip, into), Is.EqualTo(""));
        Assert.That(File.ReadAllText(Path.Combine(into, "AgOpenWeb.Desktop.exe")), Is.EqualTo("exe"));
        Assert.That(File.Exists(Path.Combine(into, "GPS_Out", "README.txt")), Is.True);
    }

    [Test]
    public void A_zip_without_the_program_or_with_a_path_that_climbs_out_is_refused()
    {
        Assert.That(UpdateRules.Unpack(MakeZip(("a/readme.txt", "x")), Path.Combine(_dir, "s1")), Does.Contain("not AgOpenWeb"));
        var evil = MakeZip(("a/AgOpenWeb.Desktop.exe", "x"), ("a/../../outside.txt", "bad"));
        Assert.That(UpdateRules.Unpack(evil, Path.Combine(_dir, "s2")), Does.Contain("outside its folder"));
        Assert.That(File.Exists(Path.Combine(_dir, "outside.txt")), Is.False);
    }

    [Test]
    public void AutoSteer_on_holds_the_update_back_and_says_why()
    {
        Assert.That(UpdateRules.WhyNotNow(true), Does.Contain("AutoSteer"));
        Assert.That(UpdateRules.WhyNotNow(false), Is.EqualTo(""));
    }

    [Test]
    public void The_helper_script_backs_up_swaps_checks_the_new_version_and_puts_the_old_one_back()
    {
        var t = UpdateScript.Text;
        Assert.That(t, Does.Contain("Backing up"));
        Assert.That(t, Does.Contain("Copy-Tree $Staged $AppDir"));
        Assert.That(t, Does.Contain("Page-Answers"));
        Assert.That(t, Does.Contain("Copy-Tree $Backup $AppDir -Mirror"));
        Assert.That(t, Does.Contain("Old version started again"));
    }

    [Test]
    public void The_helper_script_mirrors_the_staged_folder_and_de_elevates_relaunch()
    {
        var t = UpdateScript.Text;
        Assert.That(t, Does.Contain("Copy-Tree $Staged $AppDir -Mirror"));
        Assert.That(t, Does.Contain("explorer.exe"));
        Assert.That(t, Does.Contain("WindowsBuiltInRole]::Administrator"));
    }
}
