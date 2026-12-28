// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// A job's work type after it was started (fork only): a job started without one, or with the wrong one, had no way to
/// get another (a tester, 16 Dec 2026). In Fields and Jobs the Work Type box (the one a new job starts with) has
/// <i>Set on Job</i> beside its label: with a job of the field picked in the list and a work type typed or picked, it
/// sends <c>field.setWorkType|field \t job \t type</c>; the jobs list, sent again as the job's folder changed, shows it.
/// The command is <c>JobWorkTypeCommandTests</c> (ViewModels), the job service <c>JobServiceTests</c> (Services).
/// </summary>
[TestFixture]
[NonParallelizable] // AGOPENWEB_DATA is process-wide
public class JobWorkTypeLaterPageTests
{
    private string _root = null!;
    private string? _oldData;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "aow-worktype-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldData = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _root);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _oldData);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string Page(string file) => File.ReadAllText(Path.Combine(ResumeJobWorkTypeTests.WwwRoot(), file));

    /// <summary>The button sits on the Work Type label's line, at its right (the Notes line's look), above the box, and
    /// starts greyed: nothing picked yet.</summary>
    [Test]
    public void The_Work_Type_box_has_Set_on_Job_beside_its_label()
    {
        var html = Page("index.html");
        Assert.That(html, Does.Match(
            @"<div class=""fj-noteshdr""><span class=""cfg-label"">Work Type</span><button class=""cfg-act fj-mini"" id=""fj-setwt"" title=""[^""]+"" disabled>Set on Job</button></div>\s*<input class=""cfg-num fj-tx"" id=""fj-worktype"""),
            "label and button on one line, then the box");
        var css = Page(Path.Combine("css", "panels.css"));
        Assert.That(css, Does.Contain(".cfg-act:disabled { opacity: 0.4; cursor: default; pointer-events: none; }"),
            "greyed and not pressable while there is nothing to set");
    }

    /// <summary>
    /// It sends the job picked in the list (of the field picked) and the box's work type, trimmed, its tabs and line
    /// breaks (pasted text) made one space, as the tab parts the command's fields; it is pressable only
    /// with both, checked again whenever the list is drawn (a job picked, the jobs list sent again) and as the box is typed in.
    /// </summary>
    [Test]
    public void Set_on_Job_sends_the_picked_job_and_the_work_type_and_only_with_both()
    {
        var js = Page(Path.Combine("js", "fields.js"));
        var state = ResumeJobWorkTypeTests.Render("fjSetWorkTypeState");
        Assert.Multiple(() =>
        {
            Assert.That(state, Does.Contain("!!fjSelField && !!fjSelJob && fjJobsArr().some(j => j.taskName === fjSelJob)"),
                "a job of the field picked, still in its list");
            Assert.That(state, Does.Contain(".disabled = !picked || !document.getElementById('fj-worktype').value.trim();"),
                "and a work type in the box");
            Assert.That(ResumeJobWorkTypeTests.Render("renderFieldsAndJobs"), Does.Match(@"\n  fjSetWorkTypeState\(\);\s*$"),
                "checked each time the list is drawn");
            Assert.That(js, Does.Contain("document.getElementById('fj-worktype').addEventListener('input', fjSetWorkTypeState);"),
                "and as the box is typed in");
        });

        var press = Regex.Match(js, @"getElementById\('fj-setwt'\)\.addEventListener\('pointerdown', e => \{(.*?)\n\}\);", RegexOptions.Singleline);
        Assert.That(press.Success, "Set on Job has its press");
        Assert.Multiple(() =>
        {
            Assert.That(press.Groups[1].Value, Does.Contain(@"const wt = document.getElementById('fj-worktype').value.replace(/\s+/g, ' ').trim();"));
            Assert.That(press.Groups[1].Value, Does.Contain("if (!fjSelField || !fjSelJob || !wt) return;"));
            Assert.That(press.Groups[1].Value, Does.Contain(@"transport.send('field.setWorkType|' + [fjSelField, fjSelJob, wt].join('\t'));"),
                "field, job, type: the order the host reads (RemoteServerWiring.ApplyJobWorkType)");
        });
    }

    /// <summary>A job started with none and given one later reaches the page with it, in Fields and Jobs and Resume Job
    /// alike (both read the FieldOps frame's jobs).</summary>
    [Test]
    public void A_work_type_given_after_the_start_reaches_the_page_with_its_job()
    {
        var fields = Path.Combine(_root, "Fields");
        Directory.CreateDirectory(Path.Combine(fields, "Tapada"));
        var jobs = new JobService(() => fields);
        var fieldService = Substitute.For<IFieldService>();
        fieldService.GetAvailableFields(fields).Returns(new List<string> { "Tapada" });
        jobs.CreateJob("Tapada", "", "", "2026-12-16");
        jobs.SuspendCurrentJob();
        var projector = ResumeJobWorkTypeTests.Projector(jobs, fieldService, fields);
        Assert.That(ResumeJobWorkTypeTests.ReadJobs(WireCodec.EncodeFieldOps(projector.BuildFieldOps())).Single().WorkType, Is.Empty);

        Assert.That(jobs.SetWorkType("Tapada", "2026-12-16", "seeding"), Is.True);

        var read = ResumeJobWorkTypeTests.ReadJobs(WireCodec.EncodeFieldOps(projector.BuildFieldOps())).Single();
        Assert.That((read.Task, read.WorkType), Is.EqualTo(("2026-12-16", "seeding")));
    }

    /// <summary>The page's new words are in the English list the translations start from
    /// (Tools/i18n-extract.py; the host's toast is plain text, like the other wiring toasts).</summary>
    [Test]
    public void Its_words_are_in_the_English_list()
    {
        using var en = JsonDocument.Parse(Page(Path.Combine("i18n", "en.json")));
        foreach (var k in new[] { "Work Type", "Set on Job", "Give the job picked in the list this work type" })
            Assert.That(en.RootElement.TryGetProperty(k, out var v) && v.GetString() == k, Is.True, k);
    }
}
