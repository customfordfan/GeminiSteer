// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Job;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The field data card's Remaining and Time left, and the status bar's Done and Left (fork only): the ground
/// inside the field still to paint, from the coverage map, and the time to paint it at the job's pace
/// (<see cref="AgOpenWeb.Services.Fields.FieldProgressService"/>, the real service over the builder's coverage map
/// and job service, as the view model is given it). The job keeps its pace, so it goes on from there when opened
/// again; a trip off the field is not work. An area selected on the map is counted the same way, kept to the field.
/// The view model only tells it when a field's coverage is loaded and when the field closes.
/// The job keeps its work time and its time with a section on too, for the card's Work time and Sections on.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class FieldProgressTests
{
    private MainViewModelBuilder _b = null!;
    private MainViewModel _vm = null!;
    private AgOpenWeb.Services.Fields.FieldProgressService _p = null!;
    private Job _job = null!;
    private double _painted;
    private double _worked; // the strips' area; below 0, the same as painted (no overlap)

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _b = new MainViewModelBuilder();
        _painted = 0; // one fixture for every test
        _worked = -1;
        _job = new Job { TaskName = "Spray", WorkSeconds = 0, WorkPaintedSqM = 0 };
        _b.JobService.ActiveJob.Returns(_job);
        _b.CoverageMapService.ActualAreaCovered.Returns(_ => _painted);
        _b.CoverageMapService.TotalWorkedArea.Returns(_ => _worked < 0 ? _painted : _worked);
        _vm = _b.Build();
        _p = _b.FieldProgress;
        _vm.State.Field.CurrentBoundary = new Boundary
        {
            OuterBoundary = Polygon(0, 200, 0, 500),
            InnerBoundaries = { Polygon(90, 110, 240, 260) },
        };
    }

    [TearDown]
    public void TearDown() => ConfigurationStore.SetInstance(new ConfigurationStore());

    private static BoundaryPolygon Polygon(double minE, double maxE, double minN, double maxN)
    {
        var p = new BoundaryPolygon();
        p.Points.Add(new BoundaryPoint(minE, minN, 0));
        p.Points.Add(new BoundaryPoint(maxE, minN, 0));
        p.Points.Add(new BoundaryPoint(maxE, maxN, 0));
        p.Points.Add(new BoundaryPoint(minE, maxN, 0));
        p.UpdateBounds();
        return p;
    }

    [Test]
    public void The_field_is_counted_as_its_boundary_and_its_obstacles()
    {
        IReadOnlyList<IReadOnlyList<Vec2>>? asked = null;
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null)
            .Returns(c => { asked = (IReadOnlyList<IReadOnlyList<Vec2>>)c[0]; return (99600.0, 30000.0); });

        _p.CountNow();

        Assert.Multiple(() =>
        {
            Assert.That(asked, Has.Count.EqualTo(2), "the outer boundary and the obstacle (a hole)");
            Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(69600));
            Assert.That(_p.FieldPaintedSqM, Is.EqualTo(30000));
        });
    }

    [Test]
    public void The_time_left_is_at_the_job_pace_once_it_has_one_and_the_job_keeps_it()
    {
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null).Returns((99600.0, 0.0));
        ConfigurationStore.Instance.NumSections = 1;
        ConfigurationStore.Instance.Tool.SetSectionWidth(0, 1200); // a 12 m boom
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 10 / 3.6;
        // Three minutes: 2 of them spraying at 10 km/h, 1 turning (10 x 12 m x 120 s / 3.6 = 4000 m²).
        double t = 1000;
        _p.SampleJobPace(t);
        for (int s = 0; s < 180; s++)
        {
            t += 1;
            if (s < 120) _painted += 12 * 10 / 3.6;
            _p.SampleJobPace(t);
        }
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null).Returns((99600.0, _painted));
        _p.CountNow();

        double pace = _painted / 180; // m² a second of work
        Assert.Multiple(() =>
        {
            Assert.That(_p.JobPaceHaPerHour, Is.EqualTo(pace * 0.36).Within(1e-9), "2/3 of the time painting: 8 ha/h");
            Assert.That(_p.FieldTimeLeftSeconds, Is.EqualTo((99600 - _painted) / pace).Within(1e-6));
            Assert.That(_job.WorkSeconds, Is.EqualTo(180).Within(1e-9), "kept in the job (job.json)");
            Assert.That(_job.WorkPaintedSqM, Is.EqualTo(_painted).Within(1e-9));
        });

        // Standing (a refill): the time left stays what it was, not ∞.
        _vm.State.Vehicle.Speed = 0;
        double before = _p.FieldTimeLeftSeconds;
        for (int s = 0; s < 60; s++) { t += 1; _p.SampleJobPace(t); }
        Assert.That(_p.FieldTimeLeftSeconds, Is.EqualTo(before), "a stop is not work");
    }

    [Test]
    public void Driving_off_the_field_is_not_work()
    {
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = -200; // 200 m south of the fence
        _vm.State.Vehicle.Speed = 20 / 3.6;
        _p.SampleJobPace(0);
        for (int s = 1; s <= 60; s++) _p.SampleJobPace(s);

        Assert.That(_job.WorkSeconds, Is.Zero);

        _vm.State.Vehicle.Northing = -20; // a turn just outside: on the field
        for (int s = 61; s <= 70; s++) _p.SampleJobPace(s);

        Assert.That(_job.WorkSeconds, Is.EqualTo(10).Within(1e-9));
    }

    [Test]
    public void The_job_keeps_its_work_time_and_its_time_with_a_section_on()
    {
        // The field card's Work time and Sections on (fork only): moving on the field is work, a section on is
        // counted standing too (product going out). The card reads them from the service, the job keeps them.
        bool on = false;
        _b.SectionControlService.IsAnySectionOn.Returns(_ => on);
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.SampleJobPace(0);
        for (int s = 1; s <= 60; s++) { on = s > 20; _p.SampleJobPace(s); } // a minute, the last 40 s spraying
        _vm.State.Vehicle.Speed = 0;
        for (int s = 61; s <= 70; s++) _p.SampleJobPace(s);                  // stopped, a section still on

        Assert.Multiple(() =>
        {
            Assert.That(_p.JobWorkSeconds, Is.EqualTo(60).Within(1e-9));
            Assert.That(_p.JobSectionsOnSeconds, Is.EqualTo(50).Within(1e-9));
            Assert.That(_job.WorkSeconds, Is.EqualTo(60).Within(1e-9));
            Assert.That(_job.SectionsOnSeconds, Is.EqualTo(50).Within(1e-9));
        });
    }

    [Test]
    public void Another_job_in_use_starts_from_its_own_numbers_and_gets_none_of_the_first_jobs()
    {
        // The pace is one job's. No path changes the job under an open field today (a job goes with its field), but
        // the service kept one pace for whatever job was in use: another job got the first one's work, and what it
        // had kept was written over (Sourcery on fork #568).
        _b.SectionControlService.IsAnySectionOn.Returns(true);
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.Open();
        _p.SampleJobPace(0);
        for (int s = 1; s <= 60; s++) { _painted += 20; _p.SampleJobPace(s); }

        var other = new Job { TaskName = "Sow", WorkSeconds = 900, WorkPaintedSqM = 30000, SectionsOnSeconds = 700 };
        _b.JobService.ActiveJob.Returns(other);
        _p.SampleJobPace(61); // the other job's first sample: nothing counted
        Assert.Multiple(() =>
        {
            Assert.That(other.WorkSeconds, Is.EqualTo(900), "what it kept, not the first job's minute");
            Assert.That(other.WorkPaintedSqM, Is.EqualTo(30000));
            Assert.That(other.SectionsOnSeconds, Is.EqualTo(700));
            Assert.That(_p.JobWorkSeconds, Is.EqualTo(900), "the card shows the job in use");
        });

        for (int s = 62; s <= 71; s++) { _painted += 20; _p.SampleJobPace(s); }
        Assert.Multiple(() =>
        {
            Assert.That(other.WorkSeconds, Is.EqualTo(910).Within(1e-9), "and goes on from there");
            Assert.That(other.WorkPaintedSqM, Is.EqualTo(30200).Within(1e-9));
            Assert.That(other.SectionsOnSeconds, Is.EqualTo(710).Within(1e-9));
            Assert.That(_job.WorkSeconds, Is.EqualTo(60).Within(1e-9), "the first job keeps its own");
            Assert.That(_job.WorkPaintedSqM, Is.EqualTo(1200).Within(1e-9));
            Assert.That(_job.SectionsOnSeconds, Is.EqualTo(60).Within(1e-9));
        });
    }

    [Test]
    public void With_no_job_the_work_since_the_field_opened_is_kept_nowhere_and_a_job_then_in_use_starts_its_own()
    {
        _b.JobService.ActiveJob.Returns((Job?)null);
        _b.SectionControlService.IsAnySectionOn.Returns(true);
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.Open(); // a field opened without a job
        _p.SampleJobPace(0);
        for (int s = 1; s <= 30; s++) _p.SampleJobPace(s);

        Assert.Multiple(() =>
        {
            Assert.That(_p.JobWorkSeconds, Is.EqualTo(30).Within(1e-9), "the pace and the time left need it with no job too");
            Assert.That(_job.WorkSeconds, Is.Zero, "no job is in use: none is written");
        });

        _b.JobService.ActiveJob.Returns(_job);
        _p.SampleJobPace(31);
        _p.SampleJobPace(32);
        Assert.Multiple(() =>
        {
            Assert.That(_job.WorkSeconds, Is.EqualTo(1).Within(1e-9), "its own second, not the 30 before it was in use");
            Assert.That(_p.JobWorkSeconds, Is.EqualTo(1).Within(1e-9));
        });

        _b.JobService.ActiveJob.Returns((Job?)null);
        _p.SampleJobPace(33);
        Assert.Multiple(() =>
        {
            Assert.That(_p.JobWorkSeconds, Is.Zero, "the job gone: from nothing again");
            Assert.That(_job.WorkSeconds, Is.EqualTo(1).Within(1e-9), "and it keeps what it had");
        });
    }

    [Test]
    public void The_applied_area_deleted_starts_the_jobs_times_again_also_with_nothing_painted_yet()
    {
        // Driven with a section on over ground already painted elsewhere, or before the implement reached ground to
        // paint: the map's area never fell, so nothing told the pace, and the time with a section on stayed on the
        // card and in job.json after Delete Applied Area (Sourcery on fork #568).
        _b.SectionControlService.IsAnySectionOn.Returns(true);
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.Open();
        _p.SampleJobPace(0);
        for (int s = 1; s <= 45; s++) _p.SampleJobPace(s); // nothing painted
        Assert.That(_job.SectionsOnSeconds, Is.EqualTo(45).Within(1e-9));

        _p.AppliedAreaDeleted();

        Assert.Multiple(() =>
        {
            Assert.That(_p.JobWorkSeconds, Is.Zero, "on the card at once");
            Assert.That(_p.JobSectionsOnSeconds, Is.Zero);
            Assert.That(_job.WorkSeconds, Is.Zero, "and in the job, for its next save");
            Assert.That(_job.WorkPaintedSqM, Is.Zero);
            Assert.That(_job.SectionsOnSeconds, Is.Zero);
        });

        _p.SampleJobPace(46); // the first sample after it
        _p.SampleJobPace(47);
        Assert.That(_job.SectionsOnSeconds, Is.EqualTo(1).Within(1e-9), "counted again from there");
    }

    [Test]
    public void The_session_counts_the_ground_painted_and_the_work_time_over_every_field_and_job_since_the_app_opened()
    {
        // A tester asked for a count of the area and the time worked that starts again each time the app is opened
        // (12 Dec 2026): the field card's Session row.
        Assert.That(_p.Session, Is.SameAs(AgOpenWeb.Services.Fields.SessionWorkTotals.None), "a backend starts from nothing");

        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.Open();
        _p.SampleJobPace(0);
        for (int s = 1; s <= 60; s++) { _painted += 20; _p.SampleJobPace(s); } // a minute's work, 20 m² a second
        _vm.State.Vehicle.Northing = -200;                                       // 200 m south of the fence
        for (int s = 61; s <= 70; s++) { _painted += 20; _p.SampleJobPace(s); } // painting off the field
        _vm.State.Vehicle.Speed = 0;
        for (int s = 71; s <= 80; s++) _p.SampleJobPace(s);                     // standing
        Assert.That((_p.Session.WorkSeconds, _p.Session.PaintedSqM), Is.EqualTo((60.0, 1400.0)),
            "the job's work time, and its ground painted for the first time (Actual), off the field too");

        _p.Close();
        Assert.That(_p.Session.WorkSeconds, Is.EqualTo(60), "a field closing leaves it as it was");

        // Another field with another job that kept its own: its coverage loads, and only what is painted from then on
        // is the session's.
        var other = new Job { TaskName = "Sow", WorkSeconds = 900, WorkPaintedSqM = 30000 };
        _b.JobService.ActiveJob.Returns(other);
        _painted = 30000;
        _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.Open();
        _p.SampleJobPace(100);
        for (int s = 101; s <= 110; s++) { _painted += 20; _p.SampleJobPace(s); }

        Assert.Multiple(() =>
        {
            Assert.That((_p.Session.WorkSeconds, _p.Session.PaintedSqM), Is.EqualTo((70.0, 1600.0)),
                "both jobs' work since the app opened, not what the other job had kept");
            Assert.That(other.WorkSeconds, Is.EqualTo(910).Within(1e-9), "each job keeps its own");
            Assert.That(_job.WorkSeconds, Is.EqualTo(60).Within(1e-9));
        });
        _p.Close();
    }

    [Test]
    public void The_applied_area_deleted_leaves_the_session_as_it_was()
    {
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _p.Open();
        _p.SampleJobPace(0);
        for (int s = 1; s <= 30; s++) { _painted += 20; _p.SampleJobPace(s); }

        _painted = 0;
        _p.AppliedAreaDeleted();
        _p.SampleJobPace(31);
        Assert.That((_p.Session.WorkSeconds, _p.Session.PaintedSqM), Is.EqualTo((30.0, 600.0)),
            "the work was done this session: the job starts again, the session's count does not go down");

        for (int s = 32; s <= 41; s++) { _painted += 20; _p.SampleJobPace(s); }
        Assert.That((_p.Session.WorkSeconds, _p.Session.PaintedSqM), Is.EqualTo((40.0, 800.0)), "and goes on");
        _p.Close();
    }

    [Test]
    public void The_sessions_ground_is_kept_within_each_jobs_own_strips()
    {
        // Sourcery on fork #671: kept within the strips summed over the session, one job's overlap (strips over ground
        // already painted) let another job's edge cells, counted a little before their strips, past the limit.
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 8 / 3.6;
        _worked = 0;
        _p.Open();
        _p.SampleJobPace(0);
        for (int s = 1; s <= 10; s++) { _painted += 21; _worked += 20; _p.SampleJobPace(s); } // edge cells ahead
        Assert.That(_p.Session.PaintedSqM, Is.EqualTo(200).Within(1e-9), "the first job's, within its strips");
        _p.Close();

        var other = new Job { TaskName = "Sow" };
        _b.JobService.ActiveJob.Returns(other);
        _painted = 0; _worked = 0;
        _p.Open();
        _p.SampleJobPace(100);
        for (int s = 101; s <= 110; s++) { _painted += 10; _worked += 20; _p.SampleJobPace(s); } // half overlap
        Assert.Multiple(() =>
        {
            Assert.That(_p.Session.PaintedSqM, Is.EqualTo(300).Within(1e-9),
                "200 and 100, each job within its own strips (summed first it read 310)");
            Assert.That(_p.Session.WorkSeconds, Is.EqualTo(20).Within(1e-9));
        });
        _p.Close();
    }

    [Test]
    public void The_applied_area_deleted_with_no_field_open_changes_no_job()
    {
        _job.WorkSeconds = 600;
        _job.SectionsOnSeconds = 480;

        _p.AppliedAreaDeleted(); // never opened

        _p.Open();
        _p.Close();
        _p.AppliedAreaDeleted(); // closed

        Assert.Multiple(() =>
        {
            Assert.That(_job.WorkSeconds, Is.EqualTo(600));
            Assert.That(_job.SectionsOnSeconds, Is.EqualTo(480));
            Assert.That(_p.JobWorkSeconds, Is.NaN);
        });
    }

    [Test]
    public void An_area_selected_is_counted_kept_to_the_field_with_its_time_left()
    {
        // The selection: its own ring, the field's rings as the clip.
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null).Returns((99600.0, 50000.0));
        IReadOnlyList<IReadOnlyList<Vec2>>? clip = null;
        _b.CoverageMapService.MeasureCoverage(Arg.Is<IReadOnlyList<IReadOnlyList<Vec2>>>(r => r.Count == 1), Arg.Is<IReadOnlyList<IReadOnlyList<Vec2>>?>(c => c != null))
            .Returns(c => { clip = (IReadOnlyList<IReadOnlyList<Vec2>>?)c[1]; return (8000.0, 6000.0); });
        _vm.State.Vehicle.Speed = 10 / 3.6;
        ConfigurationStore.Instance.NumSections = 1;
        ConfigurationStore.Instance.Tool.SetSectionWidth(0, 1200);

        _p.Open();
        var tapped = new[] { new Vec2(-50, 0), new Vec2(80, 0), new Vec2(80, 100), new Vec2(-50, 100) };
        _p.SetAreaSelection(tapped);
        _p.CountNow();
        _p.SampleJobPace(0); // the second's sample takes the speed and the width

        // Each corner and each ring is looked at, not only how many there are (Sourcery on fork #327: other corners,
        // or a clip with another boundary, passed).
        Assert.Multiple(() =>
        {
            Assert.That(_vm.State.FieldTools.AreaSelection, Is.EqualTo(tapped), "kept for the map (the Scene), as tapped");
            Assert.That(clip, Has.Count.EqualTo(2), "kept to the field: its boundary and its obstacle");
            Assert.That(clip![0], Is.EqualTo(new[] { new Vec2(0, 0), new Vec2(200, 0), new Vec2(200, 500), new Vec2(0, 500) }),
                "the field's boundary");
            Assert.That(clip[1], Is.EqualTo(new[] { new Vec2(90, 240), new Vec2(110, 240), new Vec2(110, 260), new Vec2(90, 260) }),
                "its obstacle");
            Assert.That(_p.SelectionInsideSqM, Is.EqualTo(8000));
            Assert.That(_p.SelectionUnpaintedSqM, Is.EqualTo(2000));
            Assert.That(_p.SelectionTimeLeftSeconds, Is.EqualTo(2000 / (12 * 10 / 3.6)).Within(1e-6),
                "no pace yet: at the speed times the width");
            Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(49600), "the field counted as before");
        });

        _p.SetAreaSelection(null);
        Assert.Multiple(() =>
        {
            Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null);
            Assert.That(_p.SelectionInsideSqM, Is.NaN);
            Assert.That(_p.SelectionTimeLeftSeconds, Is.NaN);
        });
    }

    [Test]
    public void An_area_of_two_corners_or_with_a_corner_not_a_number_is_no_selection()
    {
        _p.SetAreaSelection(new[] { new Vec2(0, 0), new Vec2(10, 0) });
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null);

        _p.SetAreaSelection(new[] { new Vec2(0, 0), new Vec2(10, 0), new Vec2(double.NaN, 5) });
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null);
    }

    [Test]
    public void A_selection_with_no_field_open_or_larger_than_any_field_is_no_selection()
    {
        // One that came as the field closed was drawn on a map with no field; one billions of metres tall, with no
        // boundary to keep it to, was counted row by row over all of it (Sourcery on fork #327).
        var area = new[] { new Vec2(0, 0), new Vec2(80, 0), new Vec2(80, 100) };
        _p.SetAreaSelection(area);
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null, "no field open");

        _p.Open();
        _p.Close();
        _p.SetAreaSelection(area);
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null, "the field closed");

        _p.Open();
        _p.SetAreaSelection(new[] { new Vec2(0, 0), new Vec2(80, 0), new Vec2(80, 1e9) });
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null, "taller than any field");
        _p.SetAreaSelection(new[] { new Vec2(-15000, 0), new Vec2(15000, 0), new Vec2(0, 100) });
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null, "wider than any field");

        _p.SetAreaSelection(area);
        Assert.That(_vm.State.FieldTools.AreaSelection, Is.EqualTo(area), "an area of the field");
    }

    [Test]
    public void The_applied_area_deleted_shows_nothing_painted_at_once_and_a_count_running_then_is_dropped()
    {
        // The card showed the ground deleted until a count after the deletion ended, and a count that was running
        // with the ground as it was showed it once more (Sourcery on fork #326).
        int hostLoop = Environment.CurrentManagedThreadId;
        using var countsOnTheWorker = new System.Threading.ManualResetEventSlim(false); // held, so only the host loop's count runs
        bool deleted = false, deleteInTheCount = false;
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null).Returns(_ =>
        {
            if (Environment.CurrentManagedThreadId != hostLoop) countsOnTheWorker.Wait(10_000);
            double painted = deleted ? 0 : 30000; // what the map has as the count looks at it
            if (deleteInTheCount)
            {
                deleteInTheCount = false;
                deleted = true;
                _p.AppliedAreaDeleted();
            }
            return (99600.0, painted);
        });
        _b.CoverageMapService.MeasureCoverage(Arg.Is<IReadOnlyList<IReadOnlyList<Vec2>>>(r => r.Count == 1), Arg.Is<IReadOnlyList<IReadOnlyList<Vec2>>?>(c => c != null))
            .Returns(_ => (4000.0, deleted ? 0.0 : 1000.0));
        try
        {
            _p.Open();
            _p.SetAreaSelection(new[] { new Vec2(0, 0), new Vec2(80, 0), new Vec2(80, 100) });
            _p.CountNow();
            Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(69600));
            Assert.That(_p.SelectionUnpaintedSqM, Is.EqualTo(3000));

            deleted = true;
            _p.AppliedAreaDeleted();
            Assert.Multiple(() =>
            {
                Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(99600), "nothing painted, at once");
                Assert.That(_p.SelectionUnpaintedSqM, Is.EqualTo(4000));
            });

            // Painted again, then deleted while the field is counted: that count's ground is the ground before.
            deleted = false;
            _p.CountNow();
            Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(69600));
            deleteInTheCount = true;
            _p.CountNow();
            Assert.Multiple(() =>
            {
                Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(99600), "the count of the ground before is dropped");
                Assert.That(_p.SelectionUnpaintedSqM, Is.EqualTo(4000));
            });
        }
        finally
        {
            countsOnTheWorker.Set();
        }
    }

    [Test]
    public void Before_the_first_count_nothing_is_known()
    {
        Assert.Multiple(() =>
        {
            Assert.That(_p.FieldUnpaintedSqM, Is.NaN);
            Assert.That(_p.FieldTimeLeftSeconds, Is.NaN);
            Assert.That(_p.JobPaceHaPerHour, Is.NaN);
        });
    }

    [Test]
    public void A_field_opened_goes_on_at_the_pace_its_job_kept_and_closed_knows_nothing()
    {
        // A job opened again: 10 minutes of work and 2 ha painted are in its job.json.
        _job.WorkSeconds = 600;
        _job.WorkPaintedSqM = 20000;
        _job.SectionsOnSeconds = 480;
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null).Returns((99600.0, 20000.0));
        int timersBefore = _b.Timers.Count;

        _p.Open();

        var timer = _b.Timers[^1];
        Assert.Multiple(() =>
        {
            Assert.That(_b.Timers, Has.Count.EqualTo(timersBefore + 1), "its own timer, made when the field opens");
            Assert.That(timer.IsEnabled, Is.True);
            Assert.That(timer.Interval, Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(_p.JobPaceHaPerHour, Is.EqualTo(20000.0 / 600 * 0.36).Within(1e-9), "the job's own pace: 12 ha/h");
            Assert.That(_p.JobWorkSeconds, Is.EqualTo(600), "and its own times, for the card");
            Assert.That(_p.JobSectionsOnSeconds, Is.EqualTo(480));
            Assert.That(_p.FieldUnpaintedSqM, Is.NaN, "not counted yet");
        });

        _p.CountNow();
        Assert.That(_p.FieldTimeLeftSeconds, Is.EqualTo(79600 / (20000.0 / 600)).Within(1e-6));

        _p.SetAreaSelection(new[] { new Vec2(0, 0), new Vec2(80, 0), new Vec2(80, 100) });
        _p.Close();

        Assert.Multiple(() =>
        {
            Assert.That(timer.IsEnabled, Is.False, "stopped with the field");
            Assert.That(_p.FieldUnpaintedSqM, Is.NaN);
            Assert.That(_p.JobPaceHaPerHour, Is.NaN, "the next field's job starts its own");
            Assert.That(_p.JobWorkSeconds, Is.NaN);
            Assert.That(_p.JobSectionsOnSeconds, Is.NaN);
            Assert.That(_vm.State.FieldTools.AreaSelection, Is.Null, "the selection was the closed field's");
            Assert.That(_job.WorkSeconds, Is.EqualTo(600), "the job keeps what it had");
            Assert.That(_job.SectionsOnSeconds, Is.EqualTo(480));
        });
    }

    [Test]
    public void The_backend_stopping_stops_its_timer_and_a_tick_already_on_its_way_does_nothing()
    {
        _p.Open();
        var timer = _b.Timers[^1];
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 10 / 3.6;
        timer.Fire();
        Thread.Sleep(5);
        timer.Fire();
        double worked = _job.WorkSeconds;

        _p.Stop();
        timer.Fire();
        _p.Tick(); // one the host loop had already taken from the timer

        Assert.Multiple(() =>
        {
            Assert.That(timer.IsEnabled, Is.False);
            Assert.That(_job.WorkSeconds, Is.EqualTo(worked), "no sample after the stop");
            Assert.That(worked, Is.GreaterThan(0), "the two ticks before it were work");
        });
    }

    [Test]
    public void With_no_field_open_a_tick_samples_and_counts_nothing()
    {
        _vm.State.Vehicle.Speed = 10 / 3.6;
        _p.Tick();
        _p.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(_job.WorkSeconds, Is.Zero);
            _b.CoverageMapService.DidNotReceive().MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>?>());
        });
    }

    [Test]
    public void One_timer_serves_every_field()
    {
        // The dispatcher keeps every timer it makes until the backend goes: a new one for each field opened was one
        // more left behind each time.
        int timersBefore = _b.Timers.Count;

        _p.Open();
        var timer = _b.Timers[^1];
        _p.Close();
        _p.Open();
        _p.Close();
        _p.Open();

        Assert.Multiple(() =>
        {
            Assert.That(_b.Timers, Has.Count.EqualTo(timersBefore + 1), "the first field's timer, started again");
            Assert.That(timer.IsEnabled, Is.True);
        });

        // And it still ticks for the third field.
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 10 / 3.6;
        timer.Fire();
        Thread.Sleep(5);
        timer.Fire();
        Assert.That(_job.WorkSeconds, Is.GreaterThan(0));
        _p.Close();
    }

    [Test]
    public void A_field_opened_after_the_backend_stopped_starts_nothing()
    {
        // The backend stops on another thread while the host loop opens a field: the timer made or started after the
        // stop went on sampling the job.
        _p.Open();
        var timer = _b.Timers[^1];
        _p.Close();
        int timers = _b.Timers.Count;

        _p.Stop();
        _p.Open();
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 10 / 3.6;
        timer.Fire();
        _p.Tick();
        Thread.Sleep(5);
        _p.Tick();
        _p.SampleJobPace(1);
        _p.SampleJobPace(2);

        Assert.Multiple(() =>
        {
            Assert.That(timer.IsEnabled, Is.False);
            Assert.That(_b.Timers, Has.Count.EqualTo(timers), "no new timer either");
            Assert.That(_job.WorkSeconds, Is.Zero, "nothing sampled");
            _b.CoverageMapService.DidNotReceive().MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>?>());
        });
    }

    [Test]
    public void The_backend_stopping_waits_for_a_tick_already_at_work()
    {
        // A tick that has passed its checks goes on to sample the job: Stop returned while it did, and the job got
        // a sample after the backend had stopped.
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 10 / 3.6;
        _p.Open();
        _p.Tick();
        Thread.Sleep(5);
        using var inTheTick = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        bool hold = true;
        _b.CoverageMapService.ActualAreaCovered.Returns(_ =>
        {
            if (hold) { hold = false; inTheTick.Set(); goOn.Wait(TimeSpan.FromSeconds(10)); }
            return _painted;
        });

        var tick = Task.Run(() => _p.Tick());
        Assert.That(inTheTick.Wait(TimeSpan.FromSeconds(10)), Is.True, "the tick is at work");
        var stop = Task.Run(() => _p.Stop());
        bool stoppedEarly = stop.Wait(TimeSpan.FromMilliseconds(300));
        goOn.Set();
        Assert.Multiple(() =>
        {
            Assert.That(stoppedEarly, Is.False, "Stop waits for the tick");
            Assert.That(Task.WaitAll(new[] { tick, stop }, TimeSpan.FromSeconds(10)), Is.True);
        });

        double worked = _job.WorkSeconds;
        Thread.Sleep(5);
        _p.Tick();
        Assert.That(_job.WorkSeconds, Is.EqualTo(worked), "and no tick samples after it");
    }

    [Test]
    public void A_count_that_ends_as_the_field_closes_or_the_selection_changes_shows_nothing()
    {
        // The count runs on a worker while the host loop goes on: a field closed, or another area selected, while
        // it counts must not get the old count's numbers.
        _p.Open();
        _p.SetAreaSelection(new[] { new Vec2(0, 0), new Vec2(80, 0), new Vec2(80, 100) });
        var another = new[] { new Vec2(0, 0), new Vec2(50, 0), new Vec2(50, 50) };
        bool closeInTheFieldCount = false, selectInTheSelectionCount = false;
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null)
            .Returns(_ => { if (closeInTheFieldCount) _p.Close(); return (99600.0, 30000.0); });
        _b.CoverageMapService.MeasureCoverage(Arg.Is<IReadOnlyList<IReadOnlyList<Vec2>>>(r => r.Count == 1), Arg.Is<IReadOnlyList<IReadOnlyList<Vec2>>?>(c => c != null))
            .Returns(_ => { if (selectInTheSelectionCount) _p.SetAreaSelection(another); return (4000.0, 1000.0); });

        // Another area selected while the first is counted: the field's numbers are good, the selection's are not
        // the new area's.
        selectInTheSelectionCount = true;
        _p.CountNow();
        Assert.Multiple(() =>
        {
            Assert.That(_p.FieldUnpaintedSqM, Is.EqualTo(69600));
            Assert.That(_p.SelectionInsideSqM, Is.NaN, "the count was of the area before");
        });

        // Counted again it has its numbers; then the field closes while it is counted: nothing is the closed field's.
        selectInTheSelectionCount = false;
        _p.CountNow();
        Assert.That(_p.SelectionUnpaintedSqM, Is.EqualTo(3000));
        closeInTheFieldCount = true;
        _p.CountNow();
        Assert.Multiple(() =>
        {
            Assert.That(_p.FieldInsideSqM, Is.NaN);
            Assert.That(_p.FieldUnpaintedSqM, Is.NaN);
            Assert.That(_p.SelectionInsideSqM, Is.NaN);
        });
    }

    [Test]
    public void The_time_left_before_the_job_has_a_pace_is_from_the_last_sample()
    {
        // The Status frame is built on the web server's threads: they get the speed times the width as the host loop
        // took it at its last sample, not a read of the tractor's speed and the implement's sections of their own.
        _b.CoverageMapService.MeasureCoverage(Arg.Any<IReadOnlyList<IReadOnlyList<Vec2>>>(), null).Returns((99600.0, 39600.0));
        ConfigurationStore.Instance.NumSections = 1;
        ConfigurationStore.Instance.Tool.SetSectionWidth(0, 1200); // a 12 m boom
        _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
        _vm.State.Vehicle.Speed = 10 / 3.6;
        _p.CountNow();
        _p.SampleJobPace(0);
        double atTen = 60000 / (12 * 10 / 3.6);
        Assert.That(_p.FieldTimeLeftSeconds, Is.EqualTo(atTen).Within(1e-6));

        _vm.State.Vehicle.Speed = 5 / 3.6;
        ConfigurationStore.Instance.Tool.SetSectionWidth(0, 600);
        Assert.That(_p.FieldTimeLeftSeconds, Is.EqualTo(atTen).Within(1e-6), "until the next sample");

        _p.SampleJobPace(1);
        Assert.That(_p.FieldTimeLeftSeconds, Is.EqualTo(60000 / (6 * 5 / 3.6)).Within(1e-6));
    }

    [Test]
    public void Its_test_hooks_are_the_host_loops_too()
    {
        // SampleJobPace and CountNow read the tractor, the boundary and the job as a tick does: from another thread
        // they fail in a test build, as the tick does.
        var offLoop = Substitute.For<AgOpenWeb.Services.Interfaces.IUiDispatcher>();
        offLoop.CheckAccess().Returns(false);
        var p = new AgOpenWeb.Services.Fields.FieldProgressService(_b.CoverageMapService, _b.JobService,
            _b.SectionControlService, ConfigurationStore.Instance, _vm.State.Field, _vm.State.Vehicle,
            _vm.State.FieldTools, offLoop,
            new AgOpenWeb.Services.Threading.ManualUiTimerFactory(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgOpenWeb.Services.Fields.FieldProgressService>.Instance);

        Assert.Multiple(() =>
        {
            Assert.That(() => p.SampleJobPace(0), Throws.InvalidOperationException);
            Assert.That(() => p.CountNow(), Throws.InvalidOperationException);
            Assert.That(() => p.Tick(), Throws.InvalidOperationException);
        });
    }

    [Test]
    public void At_the_simulators_ten_x_the_job_gets_its_pace()
    {
        // The time-lapse: the motion clock runs ten times faster and the service's timer still ticks each real second,
        // so a tick is ten seconds of work. Taken for a gap (over JobPace.MaxStepSeconds), the pace never came at 10x.
        var clock = new AgOpenWeb.Models.Timing.TestClock();
        clock.AdvanceSeconds(100);
        AgOpenWeb.Models.Timing.Clock.Set(clock);
        AgOpenWeb.Models.Timing.MotionClock.Reset();
        try
        {
            ConfigurationStore.Instance.NumSections = 1;
            ConfigurationStore.Instance.Tool.SetSectionWidth(0, 1200); // a 12 m boom
            _vm.State.Vehicle.Easting = 100; _vm.State.Vehicle.Northing = 100;
            _vm.State.Vehicle.Speed = 7 / 3.6;
            _p.Open();
            var timer = _b.Timers[^1];
            AgOpenWeb.Models.Timing.MotionClock.SetScale(10);

            timer.Fire(); // the first sample
            Assert.That(timer.Interval, Is.EqualTo(TimeSpan.FromSeconds(0.1)),
                "a sample for each second of the motion clock: stops and trips off the field judged second by second, as at 1x");
            for (int s = 1; s <= 13; s++)
            {
                clock.AdvanceSeconds(1); // a timer held up to one tick a real second still counts all of it
                _painted += 233; // 12 m at 7 km/h for ten seconds
                timer.Fire();
            }

            Assert.Multiple(() =>
            {
                Assert.That(_job.WorkSeconds, Is.EqualTo(130).Within(1e-6), "13 ticks of ten seconds each");
                Assert.That(_job.WorkPaintedSqM, Is.EqualTo(13 * 233).Within(1e-6));
                Assert.That(_p.JobPaceHaPerHour, Is.EqualTo(23.3 * 0.36).Within(1e-6), "8.4 ha/h, as at 1x");
            });

            // Back to 1x between two ticks: that tick is part at 10x, and is work too.
            clock.AdvanceSeconds(0.5);
            AgOpenWeb.Models.Timing.MotionClock.SetScale(1);
            clock.AdvanceSeconds(0.5);
            timer.Fire();
            Assert.That(_job.WorkSeconds, Is.EqualTo(135.5).Within(1e-6), "5 s at 10x and half a second at 1x");
            Assert.That(timer.Interval, Is.EqualTo(TimeSpan.FromSeconds(1)), "a sample a second again");

            // At 1x again a real gap is a gap: the tablet asleep for ten seconds.
            clock.AdvanceSeconds(1);
            timer.Fire();
            clock.AdvanceSeconds(10);
            timer.Fire();
            Assert.That(_job.WorkSeconds, Is.EqualTo(136.5).Within(1e-6));

            // And a real pause just after the 10x went off is a gap too: the sample before it was at 10x, and
            // judged by the faster of the two rates (up to 50 s no gap) the 8 s the host was held up were work.
            AgOpenWeb.Models.Timing.MotionClock.SetScale(10);
            clock.AdvanceSeconds(0.1);
            timer.Fire();
            Assert.That(_job.WorkSeconds, Is.EqualTo(137.5).Within(1e-6), "a tenth of a second at 10x");
            AgOpenWeb.Models.Timing.MotionClock.SetScale(1);
            clock.AdvanceSeconds(8);
            timer.Fire();
            Assert.That(_job.WorkSeconds, Is.EqualTo(137.5).Within(1e-6), "the pause is not work");
        }
        finally
        {
            _p.Close();
            AgOpenWeb.Models.Timing.MotionClock.Reset();
            AgOpenWeb.Models.Timing.Clock.Reset();
        }
    }
}
