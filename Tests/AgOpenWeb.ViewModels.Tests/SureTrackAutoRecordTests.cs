// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.Track;
using AgOpenWeb.ViewModels.SureTrack;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// SureTrack on by default with a trusted implement receiver: the rows are recorded without anybody pressing Record
/// (<see cref="SureTrackAutoRecord"/>), through the real controller, recorder and passes.
/// </summary>
[TestFixture, NonParallelizable] // the static configuration store's implement
public class SureTrackAutoRecordTests
{
    private sealed class PoseSource : IImplementPoseSource
    {
        public ImplementPose Current;
        public ImplementPose GetCurrentPose() => Current;
    }

    private MainViewModelBuilder _builder = null!;
    private MainViewModel _vm = null!;
    private PoseSource _pose = null!;
    private SureTrackController _sureTrack = null!;
    private SureTrackAutoRecord _auto = null!;
    private readonly List<string> _told = new();
    private bool _trusted;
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

        _builder = new MainViewModelBuilder();
        _builder.SectionControlService.SectionStates.Returns(new[]
            { new SectionControlState { Index = 0, PositionLeft = -1.52, PositionRight = 1.52, IsOn = true } });
        _builder.SectionControlService.NumSections.Returns(1);
        _vm = _builder.Build();
        _pose = new PoseSource();
        var rows = new RowSelectionService();
        _sureTrack = new SureTrackController(_vm, config, rows,
            new SureTrackRecorderService(config, _pose, _builder.SectionControlService),
            new SureTrackGuidanceService(config), _builder.GpsPipelineService, new InlineUiDispatcher());
        _sureTrack.Start();
        _auto = new SureTrackAutoRecord(_sureTrack, _vm.State.Field, _vm.State.UI, config, new InlineUiDispatcher(),
            new ManualTimers(), () => _trusted);
        _told.Clear();
        _auto.Notice += _told.Add;
        _auto.Start();
        _trusted = true;
        Open("Home");
    }

    [TearDown]
    public void TearDown()
    {
        _auto.Stop();
        _sureTrack.Stop();
        var config = ConfigurationStore.Instance;
        config.NumSections = _sections;
        config.Tool.RowsPerSection = _rowsPerSection;
        config.Tool.SetSectionWidth(0, _section0);
    }

    private sealed class ManualTimers : IUiTimerFactory
    {
        public IUiTimer Create() => new ManualUiTimer();
    }

    private void Open(string name)
    {
        _vm.State.Field.ActiveField = new Models.Field { Name = name };
        _vm.IsFieldOpen = true;
    }

    private void Look(int times)
    {
        for (int i = 0; i < times; i++) _auto.Tick();
    }

    /// <summary>One pass driven north beside <paramref name="easting"/>, a GPS cycle a metre.</summary>
    private void Drive(double easting)
    {
        for (int n = 0; n <= 30; n++)
        {
            _pose.Current = new ImplementPose(easting, n, 0, IsReady: true);
            _builder.GpsPipelineService.CycleCompleted += Raise.Event<Action<GpsCycleResult>>(new GpsCycleResult());
        }
    }

    [Test]
    public void The_rows_are_recorded_by_themselves_once_the_receiver_is_followed()
    {
        Look(SureTrackAutoRecord.TrustedSeconds - 1);
        Assert.That(_sureTrack.IsRecording, Is.False, "not on the first good fix");

        Look(1);
        Assert.That(_sureTrack.IsRecording, Is.True);
        Assert.That(_told, Has.Count.EqualTo(1), "and the operator is told");

        Drive(0);
        _sureTrack.EndRecording();
        Assert.That(_vm.SavedTracks.Count(t => t.IsRow), Is.EqualTo(4), "the four rows of the pass driven");
        Assert.That(_vm.SelectedTrack, Is.Null, "no line is chosen by it");
    }

    [Test]
    public void Without_a_followed_receiver_nothing_is_recorded()
    {
        _trusted = false;
        Look(60);
        Assert.That(_sureTrack.IsRecording, Is.False);

        for (int i = 0; i < 10; i++) { _trusted = i % 3 != 0; Look(1); } // comes and goes
        Assert.That(_sureTrack.IsRecording, Is.False);
        Assert.That(_told, Is.Empty);
    }

    [Test]
    public void With_no_field_open_nothing_is_recorded()
    {
        _vm.State.Field.ActiveField = null;
        Look(10);
        Assert.That(_sureTrack.IsRecording, Is.False);
        Assert.That(_told, Is.Empty);
    }

    [Test]
    public void It_waits_while_the_operator_is_asked_something_or_the_field_is_opening()
    {
        _vm.State.UI.IsBusy = true;
        Look(10);
        Assert.That(_sureTrack.IsRecording, Is.False, "opening");

        _vm.State.UI.IsBusy = false;
        _vm.State.UI.ShowDialog(DialogType.Confirmation);
        Look(10);
        Assert.That(_sureTrack.IsRecording, Is.False, "asked");

        _vm.State.UI.CloseDialog();
        Look(1);
        Assert.That(_sureTrack.IsRecording, Is.True);
    }

    [Test]
    public void Stopped_by_hand_it_stays_stopped_until_the_field_is_opened_again()
    {
        Look(3);
        _sureTrack.StopRecording();
        Look(30);
        Assert.That(_sureTrack.IsRecording, Is.False);

        Open("Home");
        Look(3);
        Assert.That(_sureTrack.IsRecording, Is.True);
        Assert.That(_told, Has.Count.EqualTo(2), "told once for each opening");
    }

    [Test]
    public void The_receiver_lost_leaves_no_gap_in_the_recording()
    {
        Look(3);
        string? set = _sureTrack.RecordingRowSetId;
        _trusted = false;
        Look(30);
        Assert.That(_sureTrack.IsRecording, Is.True);
        Assert.That(_sureTrack.RecordingRowSetId, Is.EqualTo(set));
    }

    [Test]
    public void Guiding_along_the_rows_ends_the_recording_it_started_and_starts_none()
    {
        Look(3);
        Drive(0);
        Drive(3.04);
        _sureTrack.StopRecording();
        Open("Home");
        Look(3);
        Assert.That(_sureTrack.IsRecording, Is.True);

        _sureTrack.EnableGuidance(null);
        Assert.That(_sureTrack.Guidance.IsEnabled, Is.True);
        Look(10);
        Assert.That(_sureTrack.IsRecording, Is.False, "driving the rows again makes no new ones");
    }

    [Test]
    public void A_recording_the_operator_started_is_left_alone()
    {
        _sureTrack.StartRecording("Corn");
        string? set = _sureTrack.RecordingRowSetId;
        ConfigurationStore.Instance.Tool.RowsPerSection = 2;
        Look(10);
        Assert.That(_sureTrack.RecordingRowSetId, Is.EqualTo(set));
        Assert.That(_sureTrack.IsRecording, Is.True);
        Assert.That(_told, Is.Empty);
    }

    [Test]
    public void Another_implement_begins_a_row_set_of_its_own()
    {
        Look(3);
        Drive(0);
        string? set = _sureTrack.RecordingRowSetId;

        ConfigurationStore.Instance.Tool.RowsPerSection = 2;
        Look(2);

        Assert.That(_sureTrack.IsRecording, Is.True);
        Assert.That(_sureTrack.RecordingRowSetId, Is.Not.EqualTo(set));
        Assert.That(_vm.SavedTracks.Count(t => t.IsRow && t.RowMeta!.RowSetId == set), Is.EqualTo(4), "the first one kept");
        Assert.That(_told, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_pass_over_a_row_set_deleted_or_hidden_is_let_go_and_AutoSteer_with_it()
    {
        _sureTrack.StartRecording("West");
        Drive(0);
        _sureTrack.StopRecording();
        string west = _vm.SavedTracks.First(t => t.IsRow).RowMeta!.RowSetId!;
        _sureTrack.StartRecording("East");
        Drive(30);
        _sureTrack.StopRecording();
        _vm.State.Vehicle.Easting = 0;
        _sureTrack.EnableGuidance(null);
        var steered = _vm.SelectedTrack;
        Assert.That(steered!.Points[0].Easting, Is.EqualTo(0).Within(0.05));

        _sureTrack.SetRowSetVisible(west, false);
        Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(30).Within(0.05), "hidden: the nearest pass left");

        _sureTrack.SetRowSetVisible(west, true);
        _sureTrack.SelectNearestRow();
        Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(0).Within(0.05));
        _sureTrack.DeleteRowSet(west);
        Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(30).Within(0.05), "deleted: no pass over rows that are gone");
        Assert.That(_vm.SavedTracks.Any(t => t.RowMeta?.RowSetId == west), Is.False);
    }
}
