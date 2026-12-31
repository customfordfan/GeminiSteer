// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.Track;
using AgOpenWeb.ViewModels.SureTrack;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Use SureTrack Lines: a job of the field is chosen and its lines are steered by, through the real controller, passes,
/// recorder and job files; nothing was pressed while the job was worked.
/// </summary>
[TestFixture, NonParallelizable] // the static configuration store's implement
public class SureTrackFromJobTests
{
    private sealed class PoseSource : IImplementPoseSource
    {
        public ImplementPose Current;
        public ImplementPose GetCurrentPose() => Current;
    }

    private string _root = null!;
    private MainViewModelBuilder _builder = null!;
    private MainViewModel _vm = null!;
    private PoseSource _pose = null!;
    private SectionControlState _section = null!;
    private JobService _jobs = null!;
    private SureTrackGuidanceService _guidance = null!;
    private JobStripsService _strips = null!;
    private SureTrackController _sureTrack = null!;
    private int _sections, _rowsPerSection;
    private double _section0;

    [SetUp]
    public void SetUp()
    {
        var config = ConfigurationStore.Instance;
        (_sections, _rowsPerSection, _section0) = (config.NumSections, config.Tool.RowsPerSection, config.Tool.GetSectionWidth(0));
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 304); // four rows 76 cm apart
        config.Tool.RowsPerSection = 4;

        _root = Path.Combine(Path.GetTempPath(), "aow-st-job-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(_root, "Home");
        Directory.CreateDirectory(dir);
        var field = new Field { Name = "Home", DirectoryPath = dir, Origin = new Position { Latitude = 41.5, Longitude = -93.5 } };
        GeoJsonFieldService.Save(field, tracks: null);

        _section = new SectionControlState { Index = 0, PositionLeft = -1.52, PositionRight = 1.52, IsOn = true };
        _builder = new MainViewModelBuilder();
        _builder.SectionControlService.SectionStates.Returns(new[] { _section });
        _builder.SectionControlService.NumSections.Returns(1);
        _vm = _builder.Build();
        _pose = new PoseSource();
        _jobs = new JobService(() => _root);
        _strips = new JobStripsService(new SureTrackRecorderService(config, _pose, _builder.SectionControlService), _jobs,
            _builder.GpsPipelineService, config, _vm.State.Field, _vm.State.Vehicle, new InlineUiDispatcher());
        _guidance = new SureTrackGuidanceService(config);
        _sureTrack = new SureTrackController(_vm, config, new RowSelectionService(), _strips, _guidance,
            _builder.GpsPipelineService, new InlineUiDispatcher());
        _strips.Start();
        _sureTrack.Start();
        _vm.State.Field.ActiveField = field;
        _vm.IsFieldOpen = true;
    }

    [TearDown]
    public void TearDown()
    {
        _sureTrack.Stop();
        _strips.Stop();
        var config = ConfigurationStore.Instance;
        config.NumSections = _sections;
        config.Tool.RowsPerSection = _rowsPerSection;
        config.Tool.SetSectionWidth(0, _section0);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>A job worked in passes north at these places, a GPS cycle a metre, nothing pressed.</summary>
    private string Work(string type, params double[] eastings)
    {
        string job = _jobs.CreateJob("Home", type, "").TaskName;
        foreach (double e in eastings)
        {
            for (int n = 0; n <= 60; n++)
            {
                _section.IsOn = n < 60;
                _pose.Current = new ImplementPose(e, n, 0, IsReady: true);
                _builder.GpsPipelineService.CycleCompleted += Raise.Event<Action<GpsCycleResult>>(new GpsCycleResult());
            }
        }
        return job;
    }

    private double LineAt() => _vm.SelectedTrack!.Points.Average(p => p.Easting);

    [Test]
    public async Task The_job_chosen_gives_the_lines_and_the_nearest_is_taken()
    {
        string job = Work("Planting", 0, 3.04, 6.08);
        Assert.That(_vm.SelectedTrack, Is.Null, "nothing is chosen while the job is worked");
        Assert.That(_vm.SavedTracks, Is.Empty, "nor put among the field's lines");

        _vm.State.Vehicle.Easting = 3.2;
        _vm.State.Vehicle.Northing = 30;
        await _sureTrack.UseJob(job);

        Assert.Multiple(() =>
        {
            Assert.That(_sureTrack.JobInUse, Is.EqualTo(job));
            Assert.That(_guidance.OwnsTrack(_vm.SelectedTrack), Is.True);
            Assert.That(LineAt(), Is.EqualTo(3.04).Within(0.005), "on the middle pass, as driven");
            Assert.That(_vm.SavedTracks, Is.Empty);
        });
    }

    [Test]
    public async Task Another_job_chosen_takes_the_place_of_the_first()
    {
        string first = Work("Strip till", 0, 3.04);
        string second = Work("Planting", 0.5, 3.54);
        _vm.State.Vehicle.Northing = 30;
        await _sureTrack.UseJob(first);
        Assert.That(LineAt(), Is.EqualTo(0).Within(0.005));
        await _sureTrack.UseJob(second);
        Assert.That(LineAt(), Is.EqualTo(0.5).Within(0.005));
        Assert.That(_sureTrack.JobInUse, Is.EqualTo(second));
    }

    [Test]
    public async Task A_job_with_no_lines_is_said_and_the_ones_in_use_stay()
    {
        string job = Work("Planting", 0, 3.04);
        string empty = _jobs.CreateJob("Home", "Spraying", "").TaskName;
        await _sureTrack.UseJob(empty);
        Assert.That(_sureTrack.JobInUse, Is.Empty);
        Assert.That(_vm.SelectedTrack, Is.Null);

        await _sureTrack.UseJob(job);
        var line = _vm.SelectedTrack;
        await _sureTrack.UseJob(empty);
        await _sureTrack.UseJob("no such job");
        Assert.Multiple(() =>
        {
            Assert.That(_sureTrack.JobInUse, Is.EqualTo(job));
            Assert.That(LineAt(), Is.EqualTo(line!.Points.Average(p => p.Easting)).Within(0.001));
            Assert.That(_guidance.IsEnabled, Is.True);
        });
    }

    [Test]
    public async Task AutoSteer_goes_off_before_the_line_changes_under_the_tractor()
    {
        string job = Work("Planting", 0, 3.04);
        _vm.SelectedTrack = Models.Track.Track.FromABLine("AB", new Vec3(1, 0, 0), new Vec3(1, 100, 0));
        _vm.IsAutoSteerEngaged = true;
        await _sureTrack.UseJob(job);
        Assert.That(_vm.IsAutoSteerEngaged, Is.False);
        Assert.That(_guidance.OwnsTrack(_vm.SelectedTrack), Is.True);
    }

    [Test]
    public async Task Stopped_or_with_the_field_closed_no_line_of_the_job_is_left()
    {
        string job = Work("Planting", 0, 3.04);
        await _sureTrack.UseJob(job);
        _sureTrack.DisableGuidance();
        Assert.That((_vm.SelectedTrack, _sureTrack.JobInUse, _strips.GuidingBy), Is.EqualTo(((Models.Track.Track?)null, "", (string?)null)));

        await _sureTrack.UseJob(job);
        _vm.IsFieldOpen = false;
        Assert.That((_guidance.IsEnabled, _sureTrack.JobInUse), Is.EqualTo((false, "")));
        await _sureTrack.UseJob(job);
        Assert.That(_guidance.IsEnabled, Is.False, "no field, no lines");
    }
}
