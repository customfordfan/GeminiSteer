// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.Track;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Track;

/// <summary>
/// Where the implement's rows ran is kept by job without asking (<see cref="JobStripsService"/>), on the real job files,
/// recorder and field.
/// </summary>
[TestFixture]
public class JobStripsServiceTests
{
    private sealed class Pose : IImplementPoseSource
    {
        public ImplementPose Current;
        public ImplementPose GetCurrentPose() => Current;
    }

    private string _root = null!;
    private ConfigurationStore _store = null!;
    private Pose _pose = null!;
    private SectionControlState _section = null!;
    private JobService _jobs = null!;
    private FieldState _field = null!;
    private VehicleState _vehicle = null!;
    private JobStripsService _strips = null!;
    private Models.Field _home = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "aow-strips-" + Guid.NewGuid().ToString("N"));
        _store = new ConfigurationStore { NumSections = 1 };
        _store.Tool.SetSectionWidth(0, 304); // four rows 76 cm apart
        _store.Tool.RowsPerSection = 4;
        _pose = new Pose();
        _section = new SectionControlState { Index = 0, PositionLeft = -1.52, PositionRight = 1.52, IsOn = true };
        _jobs = new JobService(() => _root);
        _field = new FieldState();
        _vehicle = new VehicleState { FixQuality = 4 };
        _strips = Service();
        _strips.Start();
        _home = Field("Home");
        _field.ActiveField = _home;
    }

    [TearDown]
    public void TearDown()
    {
        _strips.Stop();
        Directory.Delete(_root, recursive: true);
    }

    private JobStripsService Service()
    {
        var sections = Substitute.For<ISectionControlService>();
        sections.SectionStates.Returns(new[] { _section });
        sections.NumSections.Returns(1);
        return new JobStripsService(new SureTrackRecorderService(_store, _pose, sections), _jobs,
            Substitute.For<IGpsPipelineService>(), _store, _field, _vehicle, new InlineUiDispatcher());
    }

    private Models.Field Field(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var field = new Models.Field { Name = name, DirectoryPath = dir, Origin = new Models.Position { Latitude = 41.5, Longitude = -93.5 } };
        GeoJsonFieldService.Save(field, tracks: null);
        return field;
    }

    /// <summary>One pass north beside <paramref name="easting"/>, the sections off at its end.</summary>
    private void Drive(double easting, int from = 0, int to = 60)
    {
        _section.IsOn = true;
        for (int n = from; n <= to; n++) At(easting, n);
        _section.IsOn = false;
        At(easting, to + 1);
    }

    private void At(double easting, double northing)
    {
        _pose.Current = new ImplementPose(easting, northing, 0, IsReady: true);
        _strips.Sample();
    }

    private List<Models.Track.Track> Rows(string job) => _strips.LoadRowsAsync(job).GetAwaiter().GetResult();

    private static int Passes(List<Models.Track.Track> rows) => rows.Select(r => r.RowMeta!.SourcePassIndex).Distinct().Count();

    [Test]
    public void Every_row_worked_is_kept_with_its_job_without_asking()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        Drive(0);
        Drive(3.04);

        var rows = Rows(job.TaskName);
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(8));
            Assert.That(rows.Select(r => r.RowMeta!.SourcePassIndex), Is.EqualTo(new[] { 1, 1, 1, 1, 2, 2, 2, 2 }));
            Assert.That(rows[0].Points[0].Easting, Is.EqualTo(-1.14).Within(0.001), "a millimetre from where it ran");
            Assert.That(rows[7].Points[^1].Easting, Is.EqualTo(3.04 + 1.14).Within(0.001));
            Assert.That(_strips.Jobs.Select(j => j.TaskName), Is.EqualTo(new[] { job.TaskName }));
        });
    }

    [Test]
    public void Each_job_has_its_own_strips()
    {
        var first = _jobs.CreateJob("Home", "Strip till", "");
        Drive(0);
        _section.IsOn = true;
        for (int n = 0; n <= 30; n++) At(3.04, n);              // another job in the middle of a pass
        var second = _jobs.CreateJob("Home", "Planting", "");
        for (int n = 31; n <= 60; n++) At(3.04, n);
        _section.IsOn = false;
        At(3.04, 61);

        Assert.Multiple(() =>
        {
            Assert.That(Passes(Rows(first.TaskName)), Is.EqualTo(2));
            Assert.That(Rows(first.TaskName).Max(r => r.Points[^1].Northing), Is.EqualTo(60).Within(0.01), "its first pass");
            Assert.That(Rows(second.TaskName).Min(r => r.Points[0].Northing), Is.EqualTo(31).Within(0.01));
            Assert.That(_strips.Jobs.Select(j => j.TaskName), Is.EquivalentTo(new[] { first.TaskName, second.TaskName }));
        });
    }

    [Test]
    public void Work_done_before_a_job_was_made_goes_into_the_job_made_for_it()
    {
        Drive(0);
        Assert.That(_strips.Jobs, Is.Empty);
        var job = _jobs.CreateJob("Home", "Planting", "");
        Assert.That(Rows(job.TaskName), Has.Count.EqualTo(4));
    }

    [Test]
    public void Closing_the_field_keeps_the_pass_under_way_and_the_next_field_starts_with_none()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        for (int n = 0; n <= 40; n++) At(0, n);
        _jobs.SuspendCurrentJob(); // the field's close: the job goes, then the field
        _field.ActiveField = null;
        At(0, 41);
        _field.ActiveField = Field("Away");
        At(0, 42);
        Assert.That(_strips.Jobs, Is.Empty, "the other field's jobs");

        _field.ActiveField = _home;
        At(0, 43);
        var rows = Rows(job.TaskName);
        Assert.That(rows, Has.Count.EqualTo(4));
        Assert.That(rows[0].Points[^1].Northing, Is.EqualTo(40).Within(0.01));
        Assert.That(_strips.Jobs, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_job_gone_on_with_after_a_restart_is_one_set_of_rows()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        Drive(0);
        _strips.Stop();
        _strips = Service();
        _strips.Start();
        Drive(3.04);

        var rows = Rows(job.TaskName);
        Assert.Multiple(() =>
        {
            Assert.That(Passes(rows), Is.EqualTo(2), "the second day's first pass is not the first day's");
            Assert.That(rows.Select(r => r.RowMeta!.RowSetId).Distinct().Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void Another_implement_in_the_same_job_has_rows_of_its_own()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        Drive(0);
        _store.Tool.RowsPerSection = 2;
        Drive(3.04);
        Assert.That(Rows(job.TaskName).Select(r => r.RowMeta!.RowSetId).Distinct().Count(), Is.EqualTo(2));
    }

    [Test]
    public void With_RTK_lost_no_line_is_made_and_the_pass_goes_on_when_it_is_back()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        for (int n = 0; n <= 60; n++)
        {
            _vehicle.FixQuality = n is > 20 and < 35 ? 5 : 4;
            At(n is > 20 and < 35 ? 0.6 : 0, n); // float: 60 cm off
        }
        _section.IsOn = false;
        At(0, 61);

        var rows = Rows(job.TaskName);
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(8), "each row in two pieces");
            Assert.That(Passes(rows), Is.EqualTo(1));
            Assert.That(rows.Where(r => r.RowMeta!.RowIndexInPass == 0).SelectMany(r => r.Points).Select(p => p.Easting),
                Is.All.EqualTo(-1.14).Within(0.001));
        });
    }

    [Test]
    public void Steering_by_a_jobs_lines_does_not_keep_its_rows_a_second_time_but_another_jobs_are_kept()
    {
        var planting = _jobs.CreateJob("Home", "Planting", "");
        Drive(0);
        _strips.GuidingBy = planting.TaskName;
        Drive(0.03);
        Assert.That(Rows(planting.TaskName), Has.Count.EqualTo(4));

        var spraying = _jobs.CreateJob("Home", "Spraying", "");
        Drive(0.03);
        Assert.That(Rows(spraying.TaskName), Has.Count.EqualTo(4));
    }

    [Test]
    public void The_applied_area_deleted_takes_the_strips_with_it()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        Drive(0);
        _strips.AppliedAreaDeleted();
        Assert.That(Rows(job.TaskName), Is.Empty);
        Assert.That(_strips.Jobs, Is.Empty);
        Drive(3.04);
        Assert.That(Rows(job.TaskName), Has.Count.EqualTo(4), "and the work goes on");
        Assert.That(_strips.Jobs, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_line_a_power_cut_left_unfinished_costs_that_line_only()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        Drive(0);
        Assert.That(Rows(job.TaskName), Has.Count.EqualTo(4));
        var file = GeoJsonFieldService.JobStripsPath(_home.DirectoryPath, job.TaskName);
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text[..^40]);
        Drive(3.04);
        Assert.That(Rows(job.TaskName), Has.Count.EqualTo(7));
    }

    [Test]
    public void A_job_that_was_never_worked_has_no_lines()
    {
        var job = _jobs.CreateJob("Home", "Planting", "");
        At(0, 0);
        Assert.That(Rows(job.TaskName), Is.Empty);
        Assert.That(_strips.Jobs, Is.Empty);
    }
}
