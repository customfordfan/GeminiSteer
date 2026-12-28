// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The web client has one typeface. The body set none, so every rule named its own, and text a rule
/// missed was in the browser's default serif (Times New Roman: Roll Correction, GPS Offset Fix,
/// Recorded Path, the chart and VT card titles), buttons, boxes and lists in the browser's Arial
/// 13.3 px (20 Nov 2026, measured on the 1280x800 tablet layout).
/// </summary>
[TestFixture]
public class PageFontTests
{
    [Test]
    public void The_body_sets_the_typeface_and_form_controls_take_it()
    {
        var css = Css("base.css");
        Assert.That(css, Does.Match(@"\bbody\s*\{[^}]*font-family:\s*system-ui,\s*sans-serif"), "the body's typeface");
        Assert.That(css, Does.Match(@"button,\s*input,\s*select,\s*textarea\s*\{[^}]*font-family:\s*inherit"),
            "buttons and boxes inherit it instead of the browser's Arial");
    }

    [Test]
    public void No_stylesheet_names_another_typeface()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(WwwRoot(), "css"), "*.css"))
        {
            var css = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(css, @"font(?:-family)?\s*:\s*([^;}]+)"))
            {
                var value = m.Groups[1].Value.Trim();
                bool ok = value == "inherit" || value.Contains("system-ui", StringComparison.Ordinal)
                    || value.Contains("monospace", StringComparison.Ordinal);
                Assert.That(ok, Is.True, Path.GetFileName(file) + ": " + m.Value);
            }
        }
    }

    [Test]
    public void Number_boxes_are_all_in_the_mono_face()
    {
        var css = AllCss();
        foreach (var box in new[] { ".cfg-num", ".dlg-input", ".of-input", ".bm-circin", ".bp-offin" })
        {
            var faces = Values(css, box, @"font(?:-family)?");
            Assert.That(faces, Is.Not.Empty, box + ": a typeface");
            Assert.That(faces, Has.All.Contains("monospace"), box);
        }
    }

    [Test]
    public void Words_under_an_icon_are_one_size()
    {
        var css = AllCss();
        foreach (var words in new[] { ".bm-tlbl", ".bp-lbl", ".rp-iconbtn" })
        {
            var sizes = Values(css, words, "font-size")
                .Concat(Values(css, words, "font").Select(v => Regex.Match(v, @"\d+(?:\.\d+)?px").Value))
                .ToList();
            Assert.That(sizes, Is.Not.Empty, words + ": a size");
            Assert.That(sizes, Has.All.EqualTo("12px"), words);
        }
    }

    [Test]
    public void Recorded_path_tabs_are_the_segmented_buttons_of_the_other_panels()
    {
        var html = Regex.Replace(File.ReadAllText(Path.Combine(WwwRoot(), "index.html")), "<!--.*?-->", "", RegexOptions.Singleline);
        foreach (var id in new[] { "rp-tab-rec", "rp-tab-play" })
            Assert.That(html, Does.Match("<button id=\"" + id + "\" class=\"ln-segbtn rp-tab\">"), id);
    }

    /// <summary>
    /// Every stylesheet, comments left out: a rule or a button commented out is not on the page (Sourcery on fork
    /// #303).
    /// </summary>
    private static string AllCss() => Regex.Replace(
        string.Concat(Directory.GetFiles(Path.Combine(WwwRoot(), "css"), "*.css").Order(StringComparer.Ordinal).Select(File.ReadAllText)),
        @"/\*.*?\*/", "", RegexOptions.Singleline);

    /// <summary>
    /// The values of <paramref name="property"/> (a pattern) in every rule that has <paramref name="selector"/> itself as
    /// one of its selectors, in any stylesheet and in a media rule too. Every one counts, so a later rule that sets the
    /// box another way fails the test whatever the order the page loads the stylesheets in (Sourcery on fork #303: the
    /// first rule found was checked). A rule for the selector in a context (".rp-saverow .of-input", a name box) is
    /// that context's own.
    /// </summary>
    private static List<string> Values(string css, string selector, string property)
    {
        var values = new List<string>();
        foreach (Match rule in Regex.Matches(css, @"([^{}]+)\{([^{}]*)\}"))
        {
            // The selectors are what follows the last statement before the rule (an @import, say).
            if (!rule.Groups[1].Value.Split(';')[^1].Split(',').Any(s => s.Trim() == selector))
                continue;
            foreach (Match d in Regex.Matches(rule.Groups[2].Value, @"(?:^|;)\s*(?:" + property + @")\s*:\s*([^;]+)"))
                values.Add(d.Groups[1].Value.Trim());
        }
        return values;
    }

    private static string Css(string name) => File.ReadAllText(Path.Combine(WwwRoot(), "css", name));

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
