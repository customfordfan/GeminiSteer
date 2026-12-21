// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Services.Updates;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Updates;

[TestFixture]
public sealed class AppUpdateServiceTests
{
    private const string SampleReleasesJson = """
    [
      {
        "tag_name": "v99.0.0-draft",
        "name": "Draft Release",
        "draft": true,
        "prerelease": false,
        "published_at": "2026-12-20T00:00:00Z",
        "html_url": "https://github.com/customfordfan/GeminiSteer/releases/tag/v99.0.0-draft",
        "assets": []
      },
      {
        "tag_name": "v1.2.0",
        "name": "Stable 1.2.0",
        "draft": false,
        "prerelease": false,
        "published_at": "2026-12-10T12:00:00Z",
        "html_url": "https://github.com/customfordfan/GeminiSteer/releases/tag/v1.2.0",
        "body": "Stable release notes",
        "assets": [
          { "name": "agopenweb-win-x64.zip", "size": 1024, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/v1.2.0/agopenweb-win-x64.zip" },
          { "name": "agopenweb-launcher-linux-x64.tar.gz", "size": 2048, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/v1.2.0/agopenweb-launcher-linux-x64.tar.gz" },
          { "name": "agopenweb-linux-x64.tar.gz", "size": 2000, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/v1.2.0/agopenweb-linux-x64.tar.gz" },
          { "name": "agopenweb-macos-arm64.dmg", "size": 3000, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/v1.2.0/agopenweb-macos-arm64.dmg" },
          { "name": "agopenweb-android.apk", "size": 4000, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/v1.2.0/agopenweb-android.apk" }
        ]
      },
      {
        "tag_name": "v1.1.0",
        "name": "Older Stable 1.1.0",
        "draft": false,
        "prerelease": false,
        "published_at": "2026-11-01T12:00:00Z",
        "html_url": "https://github.com/customfordfan/GeminiSteer/releases/tag/v1.1.0",
        "assets": []
      },
      {
        "tag_name": "beta",
        "name": "Rolling Beta",
        "draft": false,
        "prerelease": true,
        "published_at": "2026-12-19T06:00:00Z",
        "html_url": "https://github.com/customfordfan/GeminiSteer/releases/tag/beta",
        "body": "Beta build notes",
        "assets": [
          { "name": "agopenweb-win-x64.zip", "size": 1500, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/beta/agopenweb-win-x64.zip" }
        ]
      }
    ]
    """;

    [Test]
    public void Sources_ContainGeminiSteerAndClaudeSteer()
    {
        Assert.That(AppUpdateService.Sources.Select(s => s.OwnerRepo),
            Is.EquivalentTo(new[] { "customfordfan/GeminiSteer", "customfordfan/claudesteer" }));
    }

    [Test]
    public void ParseReleases_ReturnsLatestStableAndBeta_AndSkipsDrafts()
    {
        var source = AppUpdateService.ResolveSource("geministeer")!;
        var options = AppUpdateService.ParseReleases(SampleReleasesJson, source, "1.0.0", "win-x64");

        Assert.That(options, Has.Count.EqualTo(2));

        var stable = options.Single(o => o.Channel == "stable");
        Assert.That(stable.TagName, Is.EqualTo("v1.2.0"));
        Assert.That(stable.AssetName, Is.EqualTo("agopenweb-win-x64.zip"));
        Assert.That(stable.IsNewer, Is.True);

        var beta = options.Single(o => o.Channel == "beta");
        Assert.That(beta.TagName, Is.EqualTo("beta"));
        Assert.That(beta.AssetName, Is.EqualTo("agopenweb-win-x64.zip"));
    }

    [Test]
    public void ParseReleases_LinuxPrefersLauncherOrHeadlessAsset()
    {
        var source = AppUpdateService.ResolveSource("geministeer")!;
        var launcher = AppUpdateService.ParseReleases(SampleReleasesJson, source, "1.0.0", "linux-x64", preferHeadlessLinux: false)
            .Single(o => o.Channel == "stable");
        var headless = AppUpdateService.ParseReleases(SampleReleasesJson, source, "1.0.0", "linux-x64", preferHeadlessLinux: true)
            .Single(o => o.Channel == "stable");

        Assert.That(launcher.AssetName, Is.EqualTo("agopenweb-launcher-linux-x64.tar.gz"));
        Assert.That(headless.AssetName, Is.EqualTo("agopenweb-linux-x64.tar.gz"));
    }

    [TestCase("https://github.com/customfordfan/GeminiSteer/releases/download/beta/app.zip", true)]
    [TestCase("https://objects.githubusercontent.com/abc/app.zip", true)]
    [TestCase("http://github.com/customfordfan/GeminiSteer/releases/download/beta/app.zip", false)]
    [TestCase("https://evil.example.com/app.zip", false)]
    public void IsAllowedDownloadUrl_ValidatesHostAndScheme(string url, bool expected)
    {
        Assert.That(AppUpdateService.IsAllowedDownloadUrl(url), Is.EqualTo(expected));
    }

    [TestCase("v1.2.0", "1.1.0", true)]
    [TestCase("v1.2.0", "1.2.0", false)]
    [TestCase("v1.1.0", "1.2.0", false)]
    public void IsVersionNewer_ComparesSemver(string candidate, string current, bool expected)
    {
        Assert.That(AppUpdateService.IsVersionNewer(candidate, current), Is.EqualTo(expected));
    }

    [Test]
    public void ExtractZipSafe_RejectsPathTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "aow_upd_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "bad.zip");
            var destDir = Path.Combine(tempDir, "out");
            Directory.CreateDirectory(destDir);

            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../escape.txt");
                using var w = new StreamWriter(entry.Open());
                w.Write("nope");
            }

            Assert.Throws<InvalidDataException>(() => AppUpdateService.ExtractZipSafe(zipPath, destDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Test]
    public void WriteUpdaterScripts_ContainWaitCopyAndRelaunch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "aow_upd_scr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var ps1 = AppUpdateService.WriteWindowsUpdaterScript(tempDir, Path.Combine(tempDir, "src"), Path.Combine(tempDir, "dst"), 1234, ["--headless"]);
            var ps1Text = File.ReadAllText(ps1);
            Assert.That(ps1Text, Does.Contain("$waitPid = 1234"));
            Assert.That(ps1Text, Does.Contain("Copy-Item"));
            Assert.That(ps1Text, Does.Contain("AgOpenWeb.Desktop.exe"));
            Assert.That(ps1Text, Does.Contain("'--headless'"));

            var sh = AppUpdateService.WriteLinuxUpdaterScript(tempDir, Path.Combine(tempDir, "src"), Path.Combine(tempDir, "dst"), 5678, ["--launcher"]);
            var shText = File.ReadAllText(sh);
            Assert.That(shText, Does.Contain("WAIT_PID=5678"));
            Assert.That(shText, Does.Contain("cp -a"));
            Assert.That(shText, Does.Contain("AgOpenWeb.Desktop"));
            Assert.That(shText, Does.Contain("'--launcher'"));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Test]
    public async Task CheckAsync_BothSources_ReturnsPartialResultsIfOneFails()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("claudesteer", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { ReasonPhrase = "Boom" };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleReleasesJson, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var svc = new AppUpdateService(http, () => Path.GetTempPath(), () => Path.GetTempPath(), "1.0.0", "abcd1234");

        var result = await svc.CheckAsync("both");
        Assert.That(result.CurrentBuild, Is.EqualTo("abcd1234"));
        Assert.That(result.Releases, Has.Count.EqualTo(2));
        Assert.That(result.Releases.All(r => r.SourceId == "geministeer"), Is.True);
        Assert.That(result.Errors, Has.Count.EqualTo(1));
        Assert.That(result.Errors[0], Does.Contain("ClaudeSteer"));
    }

    [Test]
    public void ParseReleases_OnlyBetaTag_NoStableReturned_AndCapturesBuild()
    {
        const string betaOnlyJson = """
        [
          {
            "tag_name": "beta",
            "name": "Beta Build",
            "target_commitish": "eeb58ccc1234567890abcdef1234567890abcdef",
            "draft": false,
            "prerelease": false,
            "published_at": "2026-12-20T06:00:00Z",
            "assets": [
              { "name": "agopenweb-win-x64.zip", "size": 1500, "browser_download_url": "https://github.com/customfordfan/GeminiSteer/releases/download/beta/agopenweb-win-x64.zip" }
            ]
          }
        ]
        """;

        var source = AppUpdateService.ResolveSource("geministeer")!;
        var options = AppUpdateService.ParseReleases(betaOnlyJson, source, "1.0.0", "win-x64");

        Assert.That(options.Any(o => o.Channel == "stable"), Is.False);
        var beta = options.Single(o => o.Channel == "beta");
        Assert.That(beta.Build, Is.EqualTo("eeb58ccc"));
        Assert.That(beta.AssetName, Is.EqualTo("agopenweb-win-x64.zip"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
