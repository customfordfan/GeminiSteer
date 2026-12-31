// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels.SureTrack;
using Microsoft.Extensions.DependencyInjection;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// SureTrack in the "show all lines" view (fork only, <see cref="SureTrackLineList"/>): the kind of line in use
/// and no other, and a pass picked is the one steered.
/// </summary>
[TestFixture, NonParallelizable] // the backend's state lease sets the statics (ConfigurationStore.Instance)
public class SureTrackShowAllLinesTests : SureTrackOnBackend
{
    private const int RowsInPass = 8;
    private const double Spacing = 0.75;

    private SureTrackLineList List => _sp.GetRequiredService<SureTrackLineList>();
    private ISureTrackGuidanceService Guidance => _sp.GetRequiredService<ISureTrackGuidanceService>();

    // Place 0: an AB line. 1: a row recorded by hand.
    protected override void AddTracks()
    {
        var tool = _sp.GetRequiredService<ConfigurationStore>();
        tool.NumSections = 1;
        tool.Tool.SetSectionWidth(0, RowsInPass * Spacing * 100);
        _vm.SavedTracks.Add(new Track { Name = "AB", Type = TrackType.ABLine, Points = new List<Vec3> { new(-50, 0, 0), new(-50, 200, 0) } });
        _vm.SavedTracks.Add(Row("Row 1", 100, null));
    }

    // A job's work: three passes of eight rows side by side.
    private static Track[] Planted(double e0 = 0) =>
        (from pass in Enumerable.Range(0, 3)
         from row in Enumerable.Range(0, RowsInPass)
         select Row($"Corn {pass}.{row}", e0 + (pass * RowsInPass + row) * Spacing,
             new RowMetadata("a", "Corn", Spacing, pass + 1, row, RowsInPass))).ToArray();

    private static Track Row(string name, double e, RowMetadata? meta) =>
        Track.FromRow(name, new List<Vec3> { new(e, 0, 0), new(e, 100, 0), new(e, 200, 0) }, meta);

    private static double MiddleOfPass(int pass) => (pass * RowsInPass + (RowsInPass - 1) / 2.0) * Spacing;

    private SureTrackLineList.Lines? Built()
    {
        SureTrackLineList.Lines? made = null;
        OnHost(() => made = List.Build());
        return made;
    }

    private SureTrackLineList.Lines Build() => Built() ?? throw new AssertionException("SureTrack lines are in use");

    private static SureTrackLineList.Line At(SureTrackLineList.Lines lines, double e) =>
        lines.Passes.Single(l => Math.Abs(l.Track.Points[0].Easting - e) < 0.1);

    private static string Index(SureTrackLineList.Line line) => line.Index.ToString(CultureInfo.InvariantCulture);

    [Test]
    public void With_SureTrack_lines_off_there_are_none_and_looking_turns_nothing_on()
    {
        var lines = Built();
        Assert.Multiple(() =>
        {
            Assert.That(lines, Is.Null);
            Assert.That(Guidance.IsEnabled, Is.False);
            Assert.That(_vm.SelectedTrack, Is.Null);
        });
    }

    [Test]
    public void The_passes_of_the_job_in_use_are_listed_and_the_one_chosen_marked()
    {
        UseJob("Planting", Planted());
        var lines = Build();
        Assert.Multiple(() =>
        {
            Assert.That(lines.Passes.Select(l => l.Track.Points[0].Easting).OrderBy(e => e),
                Is.EqualTo(new[] { MiddleOfPass(0), MiddleOfPass(1), MiddleOfPass(2) }).Within(0.05));
            Assert.That(lines.Passes.All(l => l.Index < 0), Is.True);
            Assert.That(lines.SavedRows, Is.False, "the job's lines are in use, not the rows saved with the field");
            Assert.That(lines.Passes.Single(l => l.Active).Track, Is.SameAs(_vm.SelectedTrack));
        });
    }

    [Test]
    public void With_an_AB_line_or_contour_in_use_the_job_s_lines_are_left_out()
    {
        UseJob("Planting", Planted());
        var before = Build().Passes[0];
        OnHost(() => _vm.SelectedTrack = _vm.SavedTracks[0]);
        Assert.Multiple(() =>
        {
            Assert.That(Guidance.IsEnabled, Is.True, "the job is still switched on");
            Assert.That(Built(), Is.Null, "an AB line in use");
        });
        Press("track.pickAny", Index(before));
        Assert.That(_told, Has.Count.EqualTo(1).And.All.Contain("Show all lines"), "a line no longer shown is not chosen");

        UseJob("Planting", Planted());
        Assert.That(Built(), Is.Not.Null);
        OnHost(() => _vm.IsContourModeOn = true);
        Assert.That(Built(), Is.Null, "contour in use");
    }

    [Test]
    public void With_a_row_saved_with_the_field_in_use_the_saved_rows_are_listed()
    {
        OnHost(() => _vm.SelectedTrack = _vm.SavedTracks[1]);
        var lines = Build();
        Assert.Multiple(() =>
        {
            Assert.That(lines.SavedRows, Is.True);
            Assert.That(lines.Passes, Is.Empty);
        });
    }

    [Test]
    public void One_picked_while_guiding_is_chosen_and_kept_until_the_tractor_is_on_it()
    {
        OnHost(() => _sp.GetRequiredService<SureTrackController>().Start()); // as the backend does: it looks after each fix
        UseJob("Planting", Planted());
        var lines = Build();
        var far = At(lines, MiddleOfPass(2));

        Drive(MiddleOfPass(0));
        Press("track.pickAny", Index(far));
        Drive(MiddleOfPass(0));
        Assert.That(_vm.SelectedTrack, Is.SameAs(far.Track), "the pass under the tractor does not take its place");
        Drive(MiddleOfPass(2));
        Drive(MiddleOfPass(1));
        Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(MiddleOfPass(1)).Within(0.05), "got there, the nearest is followed again");
    }

    [Test]
    public void The_pass_the_tractor_is_heading_for_is_chosen_two_tractor_lengths_ahead_and_engaged()
    {
        var controller = _sp.GetRequiredService<SureTrackController>();
        OnHost(controller.Start); // as the backend does: it looks after each fix
        UseJob("Planting", Planted());
        Drive(MiddleOfPass(0));
        Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(MiddleOfPass(0)).Within(0.05));

        // Turned 25 degrees towards the next pass, 6 m over: 8.75 m on (two lengths of a 2.5 m wheelbase) it is 3.7 m over.
        var vehicle = _sp.GetRequiredService<ConfigurationStore>().Vehicle;
        double wheelbase = vehicle.Wheelbase;
        try
        {
            vehicle.Wheelbase = 2.5;
            Drive(MiddleOfPass(0), heading: 25);
            Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(MiddleOfPass(1)).Within(0.05), "the pass ahead");
            bool goes = false;
            OnHost(() => goes = controller.PrepareEngage());
            Assert.Multiple(() =>
            {
                Assert.That(goes, Is.True);
                Assert.That(_vm.SelectedTrack!.Points[0].Easting, Is.EqualTo(MiddleOfPass(1)).Within(0.05),
                    "AutoSteer takes the pass shown");
            });
        }
        finally { vehicle.Wheelbase = wheelbase; }
    }

    [Test]
    public void A_line_no_longer_there_is_told_and_nothing_is_chosen()
    {
        UseJob("Planting", Planted());
        var gone = Build().Passes[0];
        UseJob("Strip till", Planted(200));
        var chosen = _vm.SelectedTrack;
        Press("track.pickAny", Index(gone));
        Press("track.pickAny", "-99");
        Assert.Multiple(() =>
        {
            Assert.That(_told, Has.Count.EqualTo(2).And.All.Contain("Show all lines"));
            Assert.That(_vm.SelectedTrack, Is.SameAs(chosen));
        });
    }

    [Test]
    public void Off_again_a_line_of_the_last_list_is_not_chosen()
    {
        UseJob("Planting", Planted());
        var gone = Build().Passes[0];
        Press("suretrack.guideDisable");
        Press("track.pickAny", Index(gone));
        Assert.Multiple(() =>
        {
            Assert.That(_told, Has.Count.EqualTo(1));
            Assert.That(_vm.SelectedTrack, Is.Null);
            Assert.That(Built(), Is.Null);
        });
    }

    [Test]
    public void AutoSteer_goes_on_from_far_off_with_the_line_shown_kept()
    {
        var controller = _sp.GetRequiredService<SureTrackController>();
        UseJob("Planting", Planted());
        Drive(MiddleOfPass(2));
        var shown = _vm.SelectedTrack;
        bool goes = false;
        OnHost(() =>
        {
            _vm.State.Vehicle.Easting = -30; // far beyond the capture distance of every pass
            goes = controller.PrepareEngage();
        });
        Assert.Multiple(() =>
        {
            Assert.That(goes, Is.True);
            Assert.That(_vm.SelectedTrack, Is.SameAs(shown));
            Assert.That(_told, Is.Empty);
        });
    }

    [Test]
    public void AutoSteer_goes_on_from_far_off_with_no_line_chosen()
    {
        var controller = _sp.GetRequiredService<SureTrackController>();
        bool goes = false;
        OnHost(() =>
        {
            _vm.State.Vehicle.Easting = 130; // 30 m beside the row recorded by hand
            _vm.State.Vehicle.Northing = 100;
            _vm.State.Vehicle.Heading = 0;
            goes = controller.PrepareEngage();
        });
        Assert.Multiple(() =>
        {
            Assert.That(goes, Is.True);
            Assert.That(_vm.SelectedTrack?.Name, Is.EqualTo("Row 1"));
        });
    }

    // The tractor at an easting, heading north unless told, and the look the controller takes after a fix.
    private void Drive(double e, double heading = 0) => OnHost(() =>
    {
        _vm.State.Vehicle.Easting = e;
        _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Heading = heading;
        typeof(SureTrackController).GetMethod("AfterCycle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(_sp.GetRequiredService<SureTrackController>(), null);
    });
}
