// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Fork only: the app says it is Renato's fork (renatorgr/AgOpenWeb). Once open, nothing in it told the fork's build from
/// the official one (Renato, 9 Dec 2026): About showed only the version and the commit, and every window was "AgOpenWeb".
/// About names the fork with a link to it, and the page's title, the desktop window's, the desktop supervisor page's,
/// the Android and iOS apps' names, the Android host's notification, the installed page's name and the line under the
/// logo while the app starts say "(fork)". These
/// hold them through a sync with official develop, where a conflict on those lines could take the official's back.
/// </summary>
public class ForkNameTests
{
    private const string Name = "AgOpenWeb - GeminiSteer";
    private const string ForkUrl = "https://github.com/renatorgr/AgOpenWeb/tree/implements-extras";

    [Test]
    public void About_names_the_fork_and_links_it()
    {
        // Comments left out: a fork line commented out is not shown, and must not pass.
        var html = Regex.Replace(File.ReadAllText(Path.Combine(WwwRoot(), "index.html")), "<!--.*?-->", "", RegexOptions.Singleline);
        var about = Regex.Match(html, "<div id=\"about\" class=\"ln-panel fm-panel\">(.*?)\n  </div>", RegexOptions.Singleline);
        Assert.That(about.Success, Is.True, "the About panel");
        var fork = Regex.Match(about.Groups[1].Value,
            "<div class=\"ab-fork\">Fork: <button class=\"ab-forklink\" id=\"ab-forklink\" translate=\"no\" data-url=\"([^\"]*)\">([^<]*)</button></div>");
        Assert.That(fork.Success, Is.True, "the fork's line in About");
        Assert.That(fork.Groups[1].Value, Is.EqualTo(ForkUrl));
        Assert.That(fork.Groups[2].Value, Is.EqualTo("renatorgr/AgOpenWeb (implements-extras)"));
        Assert.That(about.Groups[1].Value, Does.Contain("With changes not in the official version"));

        var menu = File.ReadAllText(Path.Combine(WwwRoot(), "js", "app-menu.js"));
        Assert.That(menu, Does.Contain("const abForkLink = document.getElementById('ab-forklink');"));
        var press = Regex.Match(menu, @"abForkLink\.addEventListener\('pointerdown',.*?\n\}\);", RegexOptions.Singleline);
        Assert.That(press.Success, Is.True, "the fork link's press");
        Assert.That(press.Value, Does.Contain("openExternal(abForkLink.dataset.url)"));
        // Enter on the focused link, or a screen reader, gives a click with no pointer (detail 0).
        var key = Regex.Match(menu, @"abForkLink\.addEventListener\('click',.*?\n\}\);", RegexOptions.Singleline);
        Assert.That(key.Success, Is.True, "the fork link's click with no pointer");
        Assert.That(key.Value, Does.Contain("if (e.detail === 0) openExternal(abForkLink.dataset.url);"));
    }

    [Test]
    public void The_repository_button_opens_the_forks()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.That(Regex.Matches(html, "data-url=\"([^\"]*)\">GitHub Repository</button>").Select(m => m.Groups[1].Value),
            Is.EqualTo(new[] { "https://github.com/renatorgr/AgOpenWeb" }));
    }

    [Test]
    public void Check_for_updates_asks_about_the_forks_own_beta()
    {
        // It opened the official releases, whose app is another one: updated from there, the fork's stayed as it was.
        // What it asks and offers now: UpdateCheckTests.
        var html = Regex.Replace(File.ReadAllText(Path.Combine(WwwRoot(), "index.html")), "<!--.*?-->", "", RegexOptions.Singleline);
        // This fork also has the Windows updater's own two buttons (File menu and its page: UpdateServiceTests), so only
        // the Help panel's is counted here: none of them may open a page by the press alone.
        var buttons = Regex.Matches(html, "<button ([^>]*id=\"hp-updates\"[^>]*)>Check for Updates</button>");
        Assert.That(buttons, Has.Count.EqualTo(1), "the Help panel's update button");
        Assert.That(Regex.Matches(html, "<button [^>]*help-link[^>]*>Check for Updates</button>"), Is.Empty, "none that opens the official releases");
        Assert.That(buttons[0].Groups[1].Value, Is.EqualTo("class=\"fo-btn\" id=\"hp-updates\""), "no page opened by the press alone");
        Assert.That(File.ReadAllText(Path.Combine(WwwRoot(), "js", "update-check.js")), Does.Contain($"const REPO = '{AgOpenWeb.Services.Update.UpdateService.DefaultRepo}'"),
            "the same place as the File menu's updater: another fork's beta is another app");
    }

    [Test]
    public void Every_title_says_it_is_the_fork()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.That(Regex.Match(html, "<title>([^<]*)</title>").Groups[1].Value, Is.EqualTo(Name), "the page's title");

        using (var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(WwwRoot(), "manifest.webmanifest"))))
        {
            Assert.That(manifest.RootElement.GetProperty("name").GetString(), Is.EqualTo(Name), "the installed page's name");
            Assert.That(manifest.RootElement.GetProperty("short_name").GetString(), Is.EqualTo(Name), "the installed page's short name");
        }

        var launcher = File.ReadAllText(Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Desktop", "Launcher", "LauncherEntry.cs"));
        Assert.That(launcher, Does.Contain("public const string WindowTitle = \"" + Name + "\";"), "the desktop window's title");
        Assert.That(launcher, Does.Contain(".SetTitle(WindowTitle)"), "the desktop window takes it");

        var console = File.ReadAllText(Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Desktop", "Launcher", "ConsolePage.cs"));
        Assert.That(console, Does.Contain("<title>" + Name + "</title>"), "the supervisor page's title");
        Assert.That(console, Does.Contain("<h1>" + Name + "</h1>"), "the supervisor page's heading");

        var android = File.ReadAllText(Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Android", "MainActivity.cs"));
        Assert.That(android, Does.Contain("Label = \"" + Name + "\","), "the Android app's name");
        var service = File.ReadAllText(Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Android", "BackendService.cs"));
        Assert.That(service, Does.Contain("SetContentTitle(\"" + Name + "\")"), "the Android host's notification");
        Assert.That(service, Does.Contain("new NotificationChannel(ChannelId, \"" + Name + " host\""), "the Android notification channel's name");

        var ios = File.ReadAllText(Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.iOS", "AgOpenWeb.iOS.csproj"));
        Assert.That(ios, Does.Contain("<ApplicationTitle>" + Name + "</ApplicationTitle>"), "the iOS app's name");

        Assert.That(StartupSplash.StartingText, Is.EqualTo("Starting " + Name + "…"),
            "the line under the logo while the app starts, on every head (Renato, 20 Dec 2026)");
    }

    private static string WwwRoot() => Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return dir!.FullName;
    }
}
