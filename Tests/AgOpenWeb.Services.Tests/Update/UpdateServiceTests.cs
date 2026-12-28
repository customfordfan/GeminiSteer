// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using AgOpenWeb.Services.Update;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Update;

[TestFixture]
public class UpdateServiceTests
{
    private const string Current = "1111111aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string BetaCommit = "2222222bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private string _dir = "";
    private string _app = "";

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "upd-svc-" + Guid.NewGuid().ToString("N"));
        _app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(_app);
        File.WriteAllText(Path.Combine(_app, UpdateRules.ExeName), "old");
    }

    [TearDown] public void TearDown() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Fake : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode code, byte[] body)> Routes = new();
        public List<string> Asked = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Asked.Add(url);
            if (!Routes.TryGetValue(url, out var r)) r = (HttpStatusCode.NotFound, Array.Empty<byte>());
            return Task.FromResult(new HttpResponseMessage(r.code) { Content = new ByteArrayContent(r.body) });
        }
    }

    private static byte[] Utf8(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    private byte[] MakeZip(string exeText = "new")
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            var e = z.CreateEntry("agopenweb-win-x64/" + UpdateRules.ExeName);
            using var w = new StreamWriter(e.Open());
            w.Write(exeText);
        }
        return ms.ToArray();
    }

    private static string Release(string tag, byte[] zip, string? digestOverride = null) =>
        "{\"tag_name\":\"" + tag + "\",\"name\":\"" + tag + " build\",\"published_at\":\"2026-12-17T22:45:54Z\",\"assets\":[" +
        "{\"name\":\"agopenweb-win-x64.zip\",\"browser_download_url\":\"https://example.test/" + tag + ".zip\",\"size\":" + zip.Length +
        ",\"digest\":\"sha256:" + (digestOverride ?? Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant()) + "\"}]}";

    private (UpdateService svc, Fake http, List<ProcessStartInfo> started, int[] exits) Make(string compare = "ahead", byte[]? zip = null, string? digest = null, bool stable = false)
    {
        zip ??= MakeZip();
        var f = new Fake();
        const string api = "https://api.github.com/repos/o/r/";
        f.Routes[api + "releases/tags/beta"] = (HttpStatusCode.OK, Utf8(Release("beta", zip, digest)));
        f.Routes[api + "commits/beta"] = (HttpStatusCode.OK, Utf8("{\"sha\":\"" + BetaCommit + "\"}"));
        f.Routes[api + "compare/1111111aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa...2222222bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"] =
            (HttpStatusCode.OK, Utf8("{\"status\":\"" + compare + "\"}"));
        f.Routes["https://example.test/beta.zip"] = (HttpStatusCode.OK, zip);
        if (stable)
        {
            f.Routes[api + "releases/tags/stable"] = (HttpStatusCode.OK, Utf8(Release("stable", zip)));
            f.Routes[api + "commits/stable"] = (HttpStatusCode.OK, Utf8("{\"sha\":\"" + Current + "\"}"));
        }
        var started = new List<ProcessStartInfo>();
        var exits = new[] { 0 };
        var svc = new UpdateService(new HttpClient(f), "o/r", "26.7.1+" + Current, Path.Combine(_dir, "work"))
        {
            AppDir = _app,
            SupportedOverride = true,
            ExitHandler = () => exits[0]++,
            StartHelper = psi => { started.Add(psi); return true; },
        };
        return (svc, f, started, exits);
    }

    [Test]
    public async Task A_newer_beta_is_offered_and_a_stable_nobody_published_is_told_so()
    {
        var (svc, _, _, _) = Make();
        Assert.That(await svc.CheckAsync(), Is.True);
        var ch = svc.Status.Channels;
        Assert.That(ch.Single(c => c.Channel == UpdateChannel.Beta).Relation, Is.EqualTo(UpdateRelation.Newer));
        Assert.That(ch.Single(c => c.Channel == UpdateChannel.Stable).Relation, Is.EqualTo(UpdateRelation.NotPublished));
    }

    [Test]
    public async Task A_release_that_is_the_version_running_is_the_same_and_asks_nothing_more()
    {
        var (svc, http, _, _) = Make(stable: true);
        await svc.CheckAsync();
        Assert.That(svc.Status.Channels.Single(c => c.Channel == UpdateChannel.Stable).Relation, Is.EqualTo(UpdateRelation.Same));
        Assert.That(http.Asked.Any(u => u.Contains("compare/") && u.EndsWith("..." + Current)), Is.False);
    }

    [Test]
    public async Task A_release_this_version_already_has_is_older_and_cannot_be_installed()
    {
        var (svc, _, started, exits) = Make(compare: "behind");
        await svc.CheckAsync();
        Assert.That(svc.Status.Channels.First().Relation, Is.EqualTo(UpdateRelation.Older));
        Assert.That(svc.Install(UpdateChannel.Beta), Does.Contain("nothing new"));
        Assert.That(started, Is.Empty);
        Assert.That(exits[0], Is.EqualTo(0));
    }

    [Test]
    public async Task No_internet_is_told_as_a_failed_check_not_an_exception()
    {
        var (svc, http, _, _) = Make();
        http.Routes.Clear();   // everything 404s: the beta reads as not published
        await svc.CheckAsync();
        Assert.That(svc.Status.State, Is.EqualTo(UpdateStatus.Idle));
        var failing = new UpdateService(new HttpClient(new ThrowingHandler()), "o/r", "26.7.1+" + Current, Path.Combine(_dir, "w2"));
        await failing.CheckAsync();
        Assert.That(failing.Status.Channels.All(c => c.Relation == UpdateRelation.Failed), Is.True);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("no network");
    }

    [Test]
    public async Task Nothing_is_installed_before_a_check_with_AutoSteer_on_or_off_a_Windows_window()
    {
        var (svc, _, started, _) = Make();
        Assert.That(svc.Install(UpdateChannel.Beta), Does.Contain("Check for updates first"));
        await svc.CheckAsync();
        svc.BlockedReason = () => UpdateRules.WhyNotNow(true);
        Assert.That(svc.Install(UpdateChannel.Beta), Does.Contain("AutoSteer"));
        svc.BlockedReason = () => "";
        svc.SupportedOverride = false;
        Assert.That(svc.Install(UpdateChannel.Beta), Does.Contain("Windows program window"));
        Assert.That(started, Is.Empty);
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 300 && !done(); i++) await Task.Delay(20);
    }

    [Test]
    public async Task A_good_download_is_unpacked_the_helper_started_and_the_program_asked_to_close()
    {
        var (svc, _, started, exits) = Make();
        await svc.CheckAsync();
        Assert.That(svc.Install(UpdateChannel.Beta), Is.EqualTo(""));
        await Until(() => exits[0] > 0);
        Assert.That(exits[0], Is.EqualTo(1));
        Assert.That(started, Has.Count.EqualTo(1));
        var args = started[0].ArgumentList.ToList();
        Assert.That(args[args.IndexOf("-AppDir") + 1], Is.EqualTo(_app));
        Assert.That(args[args.IndexOf("-ProcessId") + 1], Is.EqualTo(Environment.ProcessId.ToString()));
        var staged = args[args.IndexOf("-Staged") + 1];
        Assert.That(File.ReadAllText(Path.Combine(staged, UpdateRules.ExeName)), Is.EqualTo("new"));
        Assert.That(File.Exists(args[args.IndexOf("-File") + 1]), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(_app, UpdateRules.ExeName)), Is.EqualTo("old"), "the program's own files are the helper's to swap, not ours");
    }

    [Test]
    public async Task A_download_that_does_not_match_its_fingerprint_is_not_used()
    {
        var (svc, _, started, exits) = Make();
        // the release says one fingerprint; the file served is another
        var http = new Fake();
        var good = MakeZip();
        var fake = Make(digest: new string('0', 64));
        await fake.svc.CheckAsync();
        Assert.That(fake.svc.Install(UpdateChannel.Beta), Is.EqualTo(""));
        await Until(() => fake.svc.Status.State == UpdateStatus.Failed);
        Assert.That(fake.svc.Status.State, Is.EqualTo(UpdateStatus.Failed));
        Assert.That(fake.svc.Status.Message, Does.Contain("fingerprint"));
        Assert.That(fake.started, Is.Empty);
        Assert.That(fake.exits[0], Is.EqualTo(0));
        Assert.That(File.ReadAllText(Path.Combine(_app, UpdateRules.ExeName)), Is.EqualTo("old"));
    }

    [Test]
    public async Task A_program_folder_that_cannot_be_updated_is_told_before_anything_is_downloaded()
    {
        var (svc, http, _, _) = Make();
        await svc.CheckAsync();
        File.Delete(Path.Combine(_app, UpdateRules.ExeName));
        Assert.That(svc.Install(UpdateChannel.Beta), Does.Contain("cannot be updated"));
        Assert.That(http.Asked.Any(u => u.EndsWith(".zip")), Is.False);
    }

    private (UpdateService svc, List<string> opened) MakeAndroid(string openerAnswer = "")
    {
        var apk = Utf8("pretend app file");
        var sha = Convert.ToHexString(SHA256.HashData(apk)).ToLowerInvariant();
        var f = new Fake();
        const string api = "https://api.github.com/repos/o/r/";
        f.Routes[api + "releases/tags/beta"] = (HttpStatusCode.OK, Utf8(
            "{\"tag_name\":\"beta\",\"name\":\"beta build\",\"published_at\":\"2026-12-17T22:45:54Z\",\"assets\":[" +
            "{\"name\":\"agopenweb-win-x64.zip\",\"browser_download_url\":\"https://example.test/win.zip\",\"size\":3,\"digest\":\"sha256:" + new string('1', 64) + "\"}," +
            "{\"name\":\"agopenweb-android.apk\",\"browser_download_url\":\"https://example.test/a.apk\",\"size\":" + apk.Length + ",\"digest\":\"sha256:" + sha + "\"}]}"));
        f.Routes[api + "commits/beta"] = (HttpStatusCode.OK, Utf8("{\"sha\":\"" + BetaCommit + "\"}"));
        f.Routes[api + "compare/" + Current + "..." + BetaCommit] = (HttpStatusCode.OK, Utf8("{\"status\":\"ahead\"}"));
        var opened = new List<string>();
        var svc = new UpdateService(new HttpClient(f), "o/r", "26.7.1+" + Current, Path.Combine(_dir, "work"))
        {
            DownloadOpener = url => { opened.Add(url); return openerAnswer; },
        };
        return (svc, opened);
    }

    [Test]
    public async Task On_Android_the_release_page_is_opened_in_the_browser_and_nothing_is_downloaded_by_the_app()
    {
        var (svc, opened) = MakeAndroid();
        Assert.That(svc.IsSupported, Is.True);
        await svc.CheckAsync();
        Assert.That(svc.Status.Channels[0].Relation, Is.EqualTo(UpdateRelation.Newer));
        Assert.That(svc.Install(UpdateChannel.Beta), Is.EqualTo(""));
        await Until(() => opened.Count > 0);
        Assert.That(opened, Is.EqualTo(new[] { "https://github.com/o/r/releases/tag/beta" }));
        await Until(() => svc.Status.Message.Contains("Install"));
        Assert.That(svc.Status.State, Is.EqualTo(UpdateStatus.Installing));
        Assert.That(Directory.Exists(Path.Combine(_dir, "work")), Is.False, "the app saved no file");
    }

    [Test]
    public async Task On_Android_a_browser_that_cannot_open_is_told_as_a_failed_update()
    {
        var (svc, _) = MakeAndroid("No browser could be opened.");
        await svc.CheckAsync();
        Assert.That(svc.Install(UpdateChannel.Beta), Is.EqualTo(""));
        await Until(() => svc.Status.State == UpdateStatus.Failed);
        Assert.That(svc.Status.State, Is.EqualTo(UpdateStatus.Failed));
        Assert.That(svc.Status.Message, Does.Contain("No browser"));
        Assert.That(svc.Install(UpdateChannel.Beta), Is.EqualTo(""), "a failed try can be pressed again");
    }

    // ---- Where updates come from (Claudesteer or GeminiSteer) ----

    private UpdateService MakeChoosable(Fake f) =>
        new(new HttpClient(f), null, "26.7.1+" + Current, Path.Combine(_dir, "work"))
        { AppDir = _app, SupportedOverride = true, ExitHandler = () => { } };

    [Test]
    public async Task Updates_come_from_Claudesteer_until_another_source_is_picked_and_the_choice_is_asked_of_GitHub_by_name()
    {
        var f = new Fake();
        var svc = MakeChoosable(f);
        Assert.That(svc.SourceId, Is.EqualTo("claudesteer"));
        await svc.CheckAsync();
        Assert.That(f.Asked, Has.All.StartsWith("https://api.github.com/repos/customfordfan/claudesteer/"));

        Assert.That(svc.SetSource("geministeer"), Is.EqualTo(""));
        f.Asked.Clear();
        await svc.CheckAsync();
        Assert.That(f.Asked, Is.Not.Empty);
        Assert.That(f.Asked, Has.All.StartsWith("https://api.github.com/repos/customfordfan/GeminiSteer/"));
        Assert.That(svc.Status.Source, Is.EqualTo("geministeer"));
        Assert.That(svc.Status.Sources!.Select(s => s.Name), Is.EqualTo(new[] { "Claudesteer", "GeminiSteer" }));
    }

    [Test]
    public async Task The_choice_is_kept_for_the_next_start_and_an_unknown_one_is_refused()
    {
        var f = new Fake();
        var a = MakeChoosable(f);
        Assert.That(a.SetSource("nonsense"), Is.Not.EqualTo(""));
        Assert.That(a.SourceId, Is.EqualTo("claudesteer"));
        Assert.That(a.SetSource("GeminiSteer".ToLowerInvariant()), Is.EqualTo(""));
        Assert.That(MakeChoosable(f).SourceId, Is.EqualTo("geministeer"));
    }

    [Test]
    public async Task Changing_the_source_forgets_what_the_last_check_found_so_it_is_never_installed_from_the_wrong_place()
    {
        var (svc, _, started, _) = Make();
        await svc.CheckAsync();
        Assert.That(svc.Status.Channels, Is.Not.Empty);
        // a test's own repository cannot be changed
        Assert.That(svc.SetSource("geministeer"), Is.Not.EqualTo(""));

        var f = new Fake();
        var s2 = MakeChoosable(f);
        s2.SetSource("geministeer");
        Assert.That(s2.Status.Channels, Is.Empty);
        Assert.That(s2.Install(UpdateChannel.Beta), Does.Contain("Check for updates first"));
        Assert.That(started, Is.Empty);
    }
}
