// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Job;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Resume Job lists every job of every field; each row said the job's name, its field, its status
/// (In progress, Done...) and when it was last opened, but not the work it is for, so two jobs of a
/// day on one field could only be told apart by name (a tester, 3 Dec 2026). The row now has the
/// job's work type under its status: the Work Type picked from the New Job list (spraying,
/// seeding...) or typed there, as the job was saved with it; a job started without one says
/// "No work type". Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // AGOPENWEB_DATA is process-wide
public class ResumeJobWorkTypeTests
{
    private string _root = null!;
    private string? _oldData;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "aow-resumejob-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>
    /// The work type chosen from the New Job list reaches the page with its job: saved by the job
    /// service, put in the FieldOps frame by the projector and read back in the order the page reads
    /// it (<c>transport.js</c>, FIELD_OPS: field, task, work type, status, last opened, notes).
    /// </summary>
    [Test]
    public void The_work_type_picked_from_the_New_Job_list_reaches_the_page_with_its_job()
    {
        var fields = Path.Combine(_root, "Fields");
        Directory.CreateDirectory(Path.Combine(fields, "Couto"));
        var jobs = new JobService(() => fields);
        var fieldService = Substitute.For<IFieldService>();
        fieldService.GetAvailableFields(fields).Returns(new List<string> { "Couto" });
        var fromList = JobWorkTypeSuggestions.Seed.First(w => w == "spraying");
        jobs.CreateJob("Couto", fromList, "", "2026-12-03_spraying");
        jobs.CreateJob("Couto", "", "", "2026-12-03");

        var frame = WireCodec.EncodeFieldOps(Projector(jobs, fieldService, fields).BuildFieldOps());
        var read = ReadJobs(frame);

        Assert.That(read.Single(j => j.Task == "2026-12-03_spraying").WorkType, Is.EqualTo("spraying"));
        Assert.That(read.Single(j => j.Task == "2026-12-03").WorkType, Is.Empty, "a job started with none has none");
        Assert.That(read.Select(j => j.Status), Is.All.EqualTo((int)JobStatus.InProgress));
    }

    /// <summary>The row puts the work type on its second line, at the right: under the status, which
    /// the job's name (flex 1) pushes to the right of the first line.</summary>
    [Test]
    public void The_Resume_Job_row_has_the_work_type_under_its_status()
    {
        var body = ResumeJobRender();
        Assert.That(body, Does.Match(
            @"<div class=""fj-jtop"">.*<span class=""fj-jst""></span></div>'\s*\+\s*'<div class=""fj-jbot""><span class=""fj-jsub""></span><span class=""fj-jwork""></span></div>"),
            "the first line ends with the status, the second line ends with the work type");
        Assert.That(body, Does.Contain("j.workType"), "the work type is the job's own, from the FieldOps frame");
        Assert.That(body, Does.Contain("tr('No work type')"), "a job with none says so");

        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "panels.css"));
        Assert.Multiple(() =>
        {
            Assert.That(Decls(css, ".fj-jname"), Does.Contain("flex: 1"), "the name pushes the status to the right");
            Assert.That(Decls(css, ".fj-jbot"), Does.Contain("display: flex"));
            Assert.That(Decls(css, ".fj-jbot .fj-jsub"), Does.Contain("flex: 1"), "the date pushes the work type to the right, under the status");
            Assert.That(Decls(css, ".fj-jwork"), Does.Contain("text-align: right"));
        });
    }

    /// <summary>A work type is the operator's own words (typed in the New Job box): it is put in as
    /// text, never as HTML.</summary>
    [Test]
    public void The_work_type_is_put_in_as_text_never_as_html()
    {
        var body = ResumeJobRender();
        Assert.That(body, Does.Contain("wk.textContent = work || tr('No work type')"));
        var sets = Regex.Matches(body, @"innerHTML\s*=\s*([^;]+);");
        Assert.That(sets, Is.Not.Empty);
        foreach (Match m in sets)
            Assert.That(Regex.Replace(m.Groups[1].Value, @"'[^']*'|\+|\s", ""), Is.Empty,
                "innerHTML only ever gets fixed text: the row's skeleton, " + m.Groups[1].Value);
    }

    /// <summary>
    /// The job's name, its field and its work type are the operator's words (Sourcery on fork #469): the page's
    /// translation (<c>i18n.js</c>) replaces any text that is one of its keys, so a work type typed as a word the
    /// app also uses would show in the screen's language, not as saved. They are marked <c>translate="no"</c>,
    /// which <c>i18n.js</c> leaves alone; "No work type" is the app's and is still translated.
    /// </summary>
    [Test]
    public void The_operators_words_on_a_job_row_are_never_translated()
    {
        AssertI18nLeavesTranslateNoAlone();

        var resume = ResumeJobRender();
        Assert.Multiple(() =>
        {
            Assert.That(resume, Does.Contain(@"<span class=""fj-jname"" translate=""no""></span>"), "Resume Job: the job's name");
            Assert.That(resume, Does.Contain(@"<span class=""fj-jwt"" translate=""no""></span>"), "Resume Job: its field");
            Assert.That(resume, Does.Contain(@"<span class=""fj-jwork""></span>"), "the work type's place is translated when it says No work type");
            var mark = resume.IndexOf("if (work) wk.setAttribute('translate', 'no');", StringComparison.Ordinal);
            Assert.That(mark, Is.GreaterThanOrEqualTo(0), "a work type saved with the job is marked as the operator's");
            Assert.That(mark, Is.LessThan(resume.IndexOf("wk.textContent", StringComparison.Ordinal)), "marked before its text is put in");
        });

        var jobs = Render("renderFieldsAndJobs");
        Assert.Multiple(() =>
        {
            Assert.That(jobs, Does.Contain(@"<span class=""fj-jname"" translate=""no""></span>"), "Fields and Jobs: the job's name");
            Assert.That(jobs, Does.Contain(@"<span class=""fj-jwt"" translate=""no""></span>"), "Fields and Jobs: its work type");
        });
    }

    /// <summary>
    /// A field's name is the operator's words wherever the page shows it (Sourcery on fork #516): Fields and Jobs showed it
    /// without <c>translate="no"</c>, so a field named as a word the app also uses showed in the screen's language there and
    /// as typed in Resume Job. Every place that puts a field's name in as text marks it: the Drive In pick, Fields and Jobs,
    /// the From Existing list (and the KML and ISO file lists, which use the same fill), the AgShare upload and download
    /// lists and the field card.
    /// </summary>
    [Test]
    public void A_fields_name_is_never_translated_wherever_it_is_shown()
    {
        AssertI18nLeavesTranslateNoAlone();
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fields.js"));
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.Multiple(() =>
        {
            Assert.That(Render("renderFieldsAndJobs", js), Does.Contain(@"<span class=""fj-fname"" translate=""no""></span>"), "Fields and Jobs");
            Assert.That(Render("showDrivePick", js, "fields"), Does.Contain(@"<span class=""dp-name"" translate=""no""></span>"), "Drive In");
            Assert.That(Render("fillSelect", js, "sel, items"), Does.Contain("o.translate = false;"), "From Existing, KML and ISO lists");
            Assert.That(Render("renderAgUpload", js), Does.Contain("nm.translate = false;"), "AgShare upload");
            Assert.That(Render("renderAgDownload", js), Does.Contain(@"<span class=""fj-jname"" translate=""no""></span>"), "AgShare download");
            Assert.That(html, Does.Contain(@"id=""fc-name"" translate=""no"""), "the field card's field and job");
        });
        // Every name put in as text in fields.js is marked in its row before it (a new list of names is marked too).
        foreach (Match m in Regex.Matches(js, @"textContent = (f\.name|j\.fieldName|j\.taskName)\b"))
        {
            var before = js[..m.Index];
            var row = before[(before.LastIndexOf("\n  for (", StringComparison.Ordinal) + 1)..];
            Assert.That(row, Does.Match(@"translate=""no""|\.translate = false"), "marked before " + m.Value);
        }
    }

    /// <summary>
    /// <c>i18n.js</c> leaves an element marked <c>translate="no"</c> and all inside it alone (Sourcery on fork #516: the
    /// test only looked for the check, not that the walk asks it): <c>skipped</c> is true inside such an element, and
    /// the two functions that change the page's words, <c>applyText</c> and <c>applyAttrs</c>, return on it before
    /// they change anything; nothing else in <c>i18n.js</c> changes a text or a translated attribute.
    /// </summary>
    private static void AssertI18nLeavesTranslateNoAlone()
    {
        var i18n = File.ReadAllText(Path.Combine(WwwRoot(), "i18n.js"));
        Assert.That(Body(i18n, "skipped", "el"), Does.Contain("el.closest('[translate=\"no\"]') !== null"), "i18n.js leaves translate=\"no\" alone");
        var text = Body(i18n, "applyText", "node");
        Assert.That(text, Does.Match(@"^\s*const parent = node\.parentElement;\s*if \(skipped\(parent\)\) return;"),
            "applyText returns for a text inside translate=\"no\" before anything else");
        var attrs = Body(i18n, "applyAttrs", "el, only");
        Assert.That(attrs, Does.Match(@"^\s*if \(skipped\(el\)\) return;"), "applyAttrs returns for an element inside translate=\"no\" first");
        // the page's words are changed in those two only
        var rest = i18n.Replace(text, "").Replace(attrs, "");
        Assert.That(rest, Does.Not.Contain(".nodeValue ="), "a text is changed by applyText only");
        Assert.That(rest, Does.Not.Contain("setAttribute(a, st.out)"), "an attribute is changed by applyAttrs only");
    }

    /// <summary>The body of <c>function name(args) {</c> ... <c>}</c> at two spaces in <c>i18n.js</c>.</summary>
    private static string Body(string js, string name, string args)
    {
        var m = Regex.Match(js, @"\n  function " + name + @"\(" + Regex.Escape(args) + @"\) \{(.*?)\n  \}", RegexOptions.Singleline);
        Assert.That(m.Success, name + " is in i18n.js");
        return m.Groups[1].Value;
    }

    private static string ResumeJobRender() => Render("renderResumeJob");

    internal static string Render(string name) => Render(name, File.ReadAllText(Path.Combine(WwwRoot(), "js", "fields.js")));

    private static string Render(string name, string js, string args = "")
    {
        var m = Regex.Match(js, @"function " + name + @"\(" + Regex.Escape(args) + @"\) \{(.*?)\n\}", RegexOptions.Singleline);
        Assert.That(m.Success, name + " is in js/fields.js");
        return m.Groups[1].Value;
    }

    internal static SceneProjector Projector(IJobService jobs, IFieldService fieldService, string fieldsDir)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = fieldsDir });
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            jobs, Substitute.For<IConfigurationService>(), Substitute.For<IAutoSteerService>(),
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), fieldService, settings,
            Substitute.For<IVehicleProfileService>(), Substitute.For<IPersistentStateService>());
    }

    /// <summary>The FieldOps frame's jobs, read as <c>transport.js</c> reads them.</summary>
    internal static List<(string Field, string Task, string WorkType, int Status)> ReadJobs(byte[] frame)
    {
        using var r = new BinaryReader(new MemoryStream(frame), Encoding.UTF8);
        Assert.That(r.ReadByte(), Is.EqualTo(WireCodec.FieldOps));
        string Str() => Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32()));
        int fc = r.ReadInt32();
        for (int k = 0; k < fc; k++) { Str(); r.ReadByte(); r.ReadDouble(); r.ReadDouble(); }
        int jc = r.ReadInt32();
        var jobs = new List<(string, string, string, int)>();
        for (int k = 0; k < jc; k++)
        {
            var field = Str(); var task = Str(); var workType = Str(); var status = r.ReadInt32();
            Str(); Str(); // last opened, notes
            jobs.Add((field, task, workType, status));
        }
        return jobs;
    }

    /// <summary>Declarations of every rule whose selector list names <paramref name="selector"/> exactly.</summary>
    private static List<string> Decls(string css, string selector)
    {
        css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
        var decls = new List<string>();
        foreach (Match m in Regex.Matches(css, @"([^{}]+)\{([^{}]*)\}"))
        {
            if (!m.Groups[1].Value.Split(',').Any(s => Regex.Replace(s.Trim(), @"\s+", " ") == selector)) continue;
            decls.AddRange(m.Groups[2].Value.Split(';').Select(d => Regex.Replace(d.Trim(), @"\s+", " ")).Where(d => d.Length > 0));
        }
        return decls;
    }

    internal static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
