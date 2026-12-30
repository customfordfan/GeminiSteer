// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// What the bookmark editor's "Search the network" offers for each page it found (fork only; Sourcery on fork #45):
/// Add is off while the page is being added, so a second tap does not add it twice, and off when the host keeps as
/// many bookmarks as it takes. The page's own function (<c>js/web-cards.js</c>) is run in node.
/// </summary>
[TestFixture]
public class WebCardSearchPageTests
{
    [Test]
    public void A_page_being_added_is_not_offered_again_until_it_comes_back_or_5_s_pass()
    {
        var r = Run("""
            bookmarks = [{ name: 'AiO', url: 'http://192.168.5.126/' }];
            const s = [searchAddState('http://192.168.5.126', 0), searchAddState('http://192.168.5.123/', 0)];
            adding.set(bare('http://192.168.5.123/'), 1000);
            s.push(searchAddState('http://192.168.5.123/', 1200), searchAddState('http://192.168.5.123/', 6100));
            bookmarks.push({ name: 'Sprayer', url: 'http://192.168.5.123/' });
            s.push(searchAddState('http://192.168.5.123/', 1300));
            out(s.join(','));
            """);
        Assert.That(r, Is.EqualTo("added,add,adding,add,added"));
    }

    [Test]
    public void At_the_most_bookmarks_a_page_is_not_offered()
    {
        var r = Run("""
            for (let i = 0; i < BOOKMARKS_MAX; i++) bookmarks.push({ name: 'p' + i, url: 'http://192.168.5.' + i + '/' });
            out(searchAddState('http://192.168.5.200/', 0) + ',' + searchAddState('http://192.168.5.3/', 0));
            """);
        Assert.That(r, Is.EqualTo("full,added"));
    }

    [Test]
    public void The_page_s_limits_are_the_host_s()
    {
        var r = Run("out(BOOKMARKS_MAX + ',' + NAME_MAX);");
        Assert.That(r, Is.EqualTo($"{WebCardBookmarks.MaxCount},{WebCardBookmarks.MaxName}"));
    }

    private static readonly string[] Names = ["BOOKMARKS_MAX", "bare", "adding", "searchAddState"];

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "web-cards.js"));
        var script = new StringBuilder("let bookmarks = [];\n");
        foreach (var name in Names) script.AppendLine(Definition(js, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-web-search-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script.ToString());
        try
        {
            var start = new ProcessStartInfo("node", path) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
            Assert.That(p.ExitCode, Is.Zero, stderr);
            return stdout.Result;
        }
        finally { File.Delete(path); }
    }

    // A `function name(...) { ... }` or a `const name = ...;` of the page (inside its module), as written.
    private static string Definition(string js, string name)
    {
        var c = Regex.Match(js, @"^\s*const " + Regex.Escape(name) + @" = [^\n]*?;", RegexOptions.Multiline);
        if (c.Success) return c.Value.Trim();
        var f = Regex.Match(js, @"^\s*function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"web-cards.js has no {name}");
        int i = js.IndexOf('{', f.Index), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[f.Index..(i + 1)].Trim();
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
