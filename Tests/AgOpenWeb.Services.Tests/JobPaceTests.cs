// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Job;
using AgOpenWeb.Services.Fields;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The job's pace (<see cref="JobPace"/>): ground painted per second of work, so the time left is what is left
/// at the pace the job has gone, turns included, and does not jump with the speed. Stops and gaps are not work;
/// a job's coverage loading is not ground painted. Fork only.
/// </summary>
[TestFixture]
public class JobPaceTests
{
    /// <summary>A 12 m boom at 8 km/h paints 26.7 m² a second.</summary>
    private const double Boom = 12, Speed = 8 / 3.6;

    [Test]
    public void Passes_and_turns_give_the_pace_of_the_whole_job()
    {
        var pace = new JobPace();
        pace.Start(0, 0);
        double t = 0, painted = 0;
        pace.Sample(t, painted, true);
        // Ten rounds of a 60 s pass and a 20 s turn (sections off).
        for (int round = 0; round < 10; round++)
        {
            for (int s = 0; s < 60; s++) { t += 1; painted += Boom * Speed; pace.Sample(t, painted, true); }
            for (int s = 0; s < 20; s++) { t += 1; pace.Sample(t, painted, true); }
        }

        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.EqualTo(800).Within(1e-9));
            Assert.That(pace.PaceSqMPerSecond, Is.EqualTo(Boom * Speed * 60 / 80).Within(1e-9),
                "three quarters of the time painting");
            Assert.That(pace.TimeLeftSeconds(10000, Boom * Speed), Is.EqualTo(10000 / (Boom * Speed * 0.75)).Within(1e-6),
                "1 ha at the job's pace, not at the speed times the width");
        });
    }

    [Test]
    public void Standing_still_and_a_gap_are_not_work()
    {
        var pace = new JobPace();
        pace.Start(0, 0);
        pace.Sample(0, 0, true);
        pace.Sample(1, 20, true);
        pace.Sample(2, 20, false);   // stopped to refill
        pace.Sample(3, 20, false);
        pace.Sample(30, 40, true);   // 27 s with no sample: the tablet slept

        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.EqualTo(1));
            Assert.That(pace.PaintedSqM, Is.EqualTo(20));
        });
    }

    [Test]
    public void In_the_simulators_time_lapse_a_sample_a_second_is_ten_seconds_of_work()
    {
        // The simulator's 10x: the clock the work is timed on runs ten times faster, and a sample came each real
        // second. Taken for a gap, the pace of a job driven at 10x never came (a 12 m boom at 7 km/h, the cloud,
        // 5 Dec 2026: 3379 m² painted in 180 s and no pace).
        var pace = new JobPace();
        pace.Start(0, 0);
        pace.Sample(0, 0, true, realSeconds: 0);
        for (int i = 1; i <= 13; i++) pace.Sample(i * 10, i * 233, true, realSeconds: i);

        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.EqualTo(130));
            Assert.That(pace.PaintedSqM, Is.EqualTo(13 * 233));
            Assert.That(pace.PaceSqMPerSecond, Is.EqualTo(23.3).Within(1e-9), "8.4 ha/h, as at 1x");
        });

        pace.Sample(130 + 70, 13 * 233 + 500, true, realSeconds: 13 + 7); // 7 real seconds with no sample: a gap at 10x too
        Assert.That(pace.WorkSeconds, Is.EqualTo(130));

        // At real time ten seconds with no sample are a gap, as before; a real time that is no number is the
        // work's own clock.
        var real = new JobPace();
        real.Start(0, 0);
        real.Sample(0, 0, true);
        real.Sample(10, 233, true);
        real.Sample(20, 466, true, realSeconds: double.NaN);
        real.Sample(30, 699, true, realSeconds: double.PositiveInfinity);
        Assert.That(real.WorkSeconds, Is.Zero);
    }

    [Test]
    public void A_gap_is_judged_on_the_real_clock_whatever_the_rate_was_meanwhile()
    {
        // A sample at 10x, the 10x switched off, then the host held up for 8 real seconds: 8 s on both clocks.
        // Judged by the faster of the rates at the two samples (10, so up to 50 s was no gap), the pause was work.
        var pace = new JobPace();
        pace.Start(0, 0);
        pace.Sample(0, 0, true, realSeconds: 0);
        pace.Sample(10, 233, true, realSeconds: 1);     // a real second at 10x
        pace.Sample(18, 233, true, realSeconds: 9);     // 8 real seconds at 1x: a gap
        Assert.That(pace.WorkSeconds, Is.EqualTo(10), "the pause is not work");

        // The 10x switched on between two samples: the second is 0.5 s at 1x and 0.5 s at 10x, 5.5 s of work in
        // one real second, and a sample every tenth of a second at 10x is a second of work each.
        pace.Sample(19, 233, true, realSeconds: 10);
        pace.Sample(24.5, 361, true, realSeconds: 11);
        for (int i = 1; i <= 10; i++) pace.Sample(24.5 + i, 361 + i * 23.3, true, realSeconds: 11 + i * 0.1);
        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.EqualTo(10 + 1 + 5.5 + 10).Within(1e-9));
            Assert.That(pace.PaintedSqM, Is.EqualTo(361 + 233).Within(1e-9));
        });
    }

    [Test]
    public void A_job_opened_again_goes_on_from_its_own_numbers_and_its_coverage_is_not_work()
    {
        var pace = new JobPace();
        pace.Start(3600, 20000);         // the job had 2 ha in an hour
        pace.Sample(100, 20000, true);   // its coverage on the map: the first sample
        pace.Sample(101, 20020, true);

        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.EqualTo(3601));
            Assert.That(pace.PaintedSqM, Is.EqualTo(20020));
            Assert.That(pace.PaceSqMPerSecond * 3600 / 10000, Is.EqualTo(2.0).Within(0.01), "2 ha/h at once");
        });
    }

    [Test]
    public void The_time_with_a_section_on_counts_moving_or_not_and_leaves_gaps_out()
    {
        // The field card's Sections on: product going out, whether the tractor moves or not; Work time only moving.
        var pace = new JobPace();
        pace.Start(0, 0);
        pace.Sample(0, 0, true, sectionsOn: false);
        for (int s = 1; s <= 60; s++) pace.Sample(s, s * Boom * Speed, true, sectionsOn: s > 20); // 40 s spraying
        for (int s = 61; s <= 70; s++) pace.Sample(s, 60 * Boom * Speed, false, sectionsOn: true); // standing, on
        pace.Sample(100, 60 * Boom * Speed, true, sectionsOn: true);                               // 30 s with no sample

        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.EqualTo(60));
            Assert.That(pace.SectionsOnSeconds, Is.EqualTo(50), "40 s moving and 10 s standing, the gap not");
        });

        // In the simulator's time-lapse a sample a second is ten seconds with a section on, as it is of work.
        var lapse = new JobPace();
        lapse.Start(0, 0);
        for (int s = 0; s <= 300; s += 10) lapse.Sample(s, s * Boom * Speed, true, realSeconds: s / 10.0, sectionsOn: true);
        lapse.Sample(400, 300 * Boom * Speed, true, realSeconds: 40, sectionsOn: true); // 10 real seconds: a gap
        Assert.That(lapse.SectionsOnSeconds, Is.EqualTo(300));
    }

    [Test]
    public void A_job_opened_again_goes_on_from_its_time_with_a_section_on_and_keeps_it()
    {
        var job = new Job { WorkSeconds = 3600, WorkPaintedSqM = 20000, SectionsOnSeconds = 3000 };
        var pace = new JobPace();
        pace.Start(job);
        pace.Sample(100, 20000, true, sectionsOn: true); // its coverage on the map: the first sample
        pace.Sample(101, 20020, true, sectionsOn: true);
        pace.CopyTo(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.WorkSeconds, Is.EqualTo(3601));
            Assert.That(job.WorkPaintedSqM, Is.EqualTo(20020));
            Assert.That(job.SectionsOnSeconds, Is.EqualTo(3001));
        });

        pace.Start((Job?)null); // no job: from nothing
        Assert.That(pace.SectionsOnSeconds, Is.Zero);
    }

    [Test]
    public void What_the_job_keeps_is_one_object_put_in_its_place_whole()
    {
        // The coverage autosave writes job.json from a worker thread while the host loop samples the pace: as three
        // properties written one by one, a save could keep the work time of one sample beside the painted ground
        // of the next (Sourcery on fork #568).
        var job = new Job();
        var pace = new JobPace();
        pace.Start(job);
        pace.Sample(0, 0, true, sectionsOn: true);
        pace.Sample(1, 20, true, sectionsOn: true);
        pace.CopyTo(job);
        var first = job.Work;
        pace.Sample(2, 40, true, sectionsOn: true);
        pace.CopyTo(job);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(new JobWorkTotals(1, 20, 1)), "what a save took before the next sample is that sample's");
            Assert.That(job.Work, Is.EqualTo(new JobWorkTotals(2, 40, 2)));
            Assert.That(job.Work, Is.Not.SameAs(first), "replaced, not changed");
            Assert.That((job.WorkSeconds, job.WorkPaintedSqM, job.SectionsOnSeconds), Is.EqualTo((2.0, 40.0, 2.0)),
                "the three properties read it");
        });
    }

    [Test]
    public void A_jobs_numbers_set_one_by_one_are_all_kept()
    {
        var job = new Job { WorkSeconds = 3600, WorkPaintedSqM = 20000, SectionsOnSeconds = 3000 };
        job.WorkSeconds = 3700;

        Assert.That(job.Work, Is.EqualTo(new JobWorkTotals(3700, 20000, 3000)));
    }

    [Test]
    public void Coverage_loading_between_two_samples_is_not_ground_painted()
    {
        var pace = new JobPace();
        pace.Start(0, 0);
        pace.Sample(0, 0, true);
        pace.Sample(1, 50000, true); // 5 ha in a second: another job's coverage loaded

        Assert.That(pace.PaintedSqM, Is.Zero);
    }

    [Test]
    public void The_applied_area_deleted_starts_the_pace_again()
    {
        var pace = new JobPace();
        pace.Start(600, 10000, 500);
        pace.Sample(0, 10000, true);
        pace.Sample(1, 0, true);

        Assert.Multiple(() =>
        {
            Assert.That(pace.WorkSeconds, Is.Zero);
            Assert.That(pace.PaintedSqM, Is.Zero);
            Assert.That(pace.SectionsOnSeconds, Is.Zero, "the time with a section on too");
        });
    }

    [Test]
    public void Each_sample_says_what_it_added_the_ground_painted_for_the_first_time_working_or_not()
    {
        // The field card's Session row adds these (SessionWorkTotals): its area agrees with Actual, which grows with
        // every cell painted for the first time, moving or standing, on the field or off it; its time with Work time.
        var pace = new JobPace();
        pace.Start(600, 10000);
        pace.Sample(0, 10000, true);
        Assert.That((pace.StepWorkSeconds, pace.StepNewSqM), Is.EqualTo((0.0, 0.0)), "the first sample adds nothing");

        pace.Sample(1, 10020, true);
        Assert.That((pace.StepWorkSeconds, pace.StepNewSqM), Is.EqualTo((1.0, 20.0)), "a second of work, 20 m² new");

        pace.Sample(2, 10030, false);
        Assert.Multiple(() =>
        {
            Assert.That(pace.StepWorkSeconds, Is.Zero, "standing or off the field is no work");
            Assert.That(pace.StepNewSqM, Is.EqualTo(10), "but the ground painted then is new ground");
            Assert.That(pace.PaintedSqM, Is.EqualTo(10020), "which the pace leaves out");
        });

        pace.Sample(3, 10030, true);
        Assert.That(pace.StepNewSqM, Is.Zero, "over ground already painted: nothing new");

        pace.Sample(30, 10050, true); // 27 s with no sample: the tablet slept
        Assert.That((pace.StepWorkSeconds, pace.StepNewSqM), Is.EqualTo((0.0, 0.0)), "a gap adds nothing");

        pace.Sample(31, 60050, true); // 5 ha in a second: another job's coverage loaded
        Assert.That(pace.StepNewSqM, Is.Zero, "a coverage loading is not ground painted");

        pace.Sample(32, 0, true); // the applied area deleted
        Assert.That((pace.StepWorkSeconds, pace.StepNewSqM), Is.EqualTo((0.0, 0.0)), "the job started again adds nothing");

        pace.Sample(33, 15, true);
        pace.Start(0, 0);
        Assert.That((pace.StepWorkSeconds, pace.StepNewSqM), Is.EqualTo((0.0, 0.0)), "another job: nothing added yet");
    }

    [Test]
    public void The_sessions_totals_add_what_each_sample_added_and_never_go_down()
    {
        var s = SessionWorkTotals.None.Plus(1, 20, 20).Plus(0, 10, 12).Plus(1, 0, 0);
        Assert.Multiple(() =>
        {
            Assert.That(s, Is.EqualTo(new SessionWorkTotals(2, 0, 30, 32)));
            Assert.That(s.PaintedSqM, Is.EqualTo(30), "the ground painted once, overlap left out");
            Assert.That(s.Plus(-5, -100, -100), Is.SameAs(s), "a step down (the job started again) takes nothing away");
            Assert.That(s.Plus(double.NaN, double.PositiveInfinity, double.NaN), Is.SameAs(s), "nor does a step that is no number");
            Assert.That(s.Plus(0, 0, 0), Is.SameAs(s), "nothing added: the same object, not a new one a second");
        });
    }

    [Test]
    public void The_next_job_keeps_the_jobs_ground_within_its_own_strips()
    {
        // Sourcery on fork #671: one job's edge cells ahead of its strips, another's overlap.
        var s = SessionWorkTotals.None.Plus(10, 210, 200).NextJob();
        Assert.That(s, Is.EqualTo(new SessionWorkTotals(10, 200, 0, 0)), "the first job's 210 kept within its 200");
        Assert.That(s.NextJob(), Is.SameAs(s), "nothing counted since: the same object");
        s = s.Plus(10, 100, 200);
        Assert.That(s.PaintedSqM, Is.EqualTo(300), "the second job's 100 within its 200: 300, where summed first it was 310");
    }

    [Test]
    public void The_sessions_ground_is_kept_within_what_the_strips_covered_as_the_card_keeps_Actual_within_Worked()
    {
        // In the simulator, a 3 m implement with no overlap: the cells on its edges count as painted a little before its
        // strips do, Actual read 0.33 ha beside Worked 0.32 (12 Dec 2026), and the card shows 0.32 for both.
        var pace = new JobPace();
        pace.Start(0, 0);
        var s = SessionWorkTotals.None;
        pace.Sample(0, 0, true, workedSqM: 0);
        for (int t = 1; t <= 10; t++)
        {
            pace.Sample(t, t * 20.6, true, workedSqM: t * 20.0);
            s = s.Plus(pace.StepWorkSeconds, pace.StepNewSqM, pace.StepWorkedSqM);
        }
        Assert.Multiple(() =>
        {
            Assert.That(pace.StepWorkedSqM, Is.EqualTo(20).Within(1e-9), "the strips' step, by the same rules");
            Assert.That(s.PaintedSqM, Is.EqualTo(200).Within(1e-9), "within the strips: what the card shows as Actual");
        });

        // Overlap: the strips cover the same ground again, nothing new is painted, and the session's ground stays.
        for (int t = 11; t <= 15; t++)
        {
            pace.Sample(t, 206, true, workedSqM: t * 20.0);
            s = s.Plus(pace.StepWorkSeconds, pace.StepNewSqM, pace.StepWorkedSqM);
        }
        Assert.That(s.PaintedSqM, Is.EqualTo(206).Within(1e-9), "the cells painted once, now under the strips");

        pace.Sample(16, 226, true); // a sample with no worked area given
        Assert.That(pace.StepWorkedSqM, Is.Zero, "none given: no step");
    }

    [Test]
    public void Before_two_minutes_of_work_the_time_left_is_at_the_speed_and_width()
    {
        var pace = new JobPace();
        pace.Start(0, 0);
        pace.Sample(0, 0, true);
        for (int s = 1; s <= 60; s++) pace.Sample(s, s * Boom * Speed, true);

        Assert.Multiple(() =>
        {
            Assert.That(pace.PaceSqMPerSecond, Is.NaN, "a minute is not a pace yet");
            Assert.That(pace.TimeLeftSeconds(10000, Boom * Speed), Is.EqualTo(10000 / (Boom * Speed)).Within(1e-6));
            Assert.That(pace.TimeLeftSeconds(10000, 0), Is.NaN, "standing, with no pace: not known");
            Assert.That(pace.TimeLeftSeconds(0, 0), Is.Zero, "nothing left");
        });
    }

    /// <summary>The ask (23 Nov 2026): at a nearly steady speed, with the small changes a slope makes, the
    /// time left jumped. 8 km/h ± 1 km/h, a reading a second, 10 ha to do: from ten minutes in, the time the
    /// job will end (now plus the time left) by the speed times the width swings by more than 10 minutes;
    /// at the job's pace it moves by under a minute.</summary>
    [Test]
    public void At_a_speed_that_wobbles_the_time_left_holds_steady()
    {
        var pace = new JobPace();
        pace.Start(0, 0);
        var rng = new Random(3);
        double t = 0, painted = 0, left = 100000;
        pace.Sample(t, painted, true);
        double minInstant = double.MaxValue, maxInstant = 0, minPace = double.MaxValue, maxPace = 0;
        for (int s = 0; s < 1800; s++)
        {
            double v = (8 + (rng.NextDouble() * 2 - 1)) / 3.6;
            t += 1; painted += Boom * v; left -= Boom * v;
            pace.Sample(t, painted, true);
            if (s < 600) continue;
            double instantEnd = t + left / (Boom * v), paceEnd = t + pace.TimeLeftSeconds(left, Boom * v);
            minInstant = Math.Min(minInstant, instantEnd); maxInstant = Math.Max(maxInstant, instantEnd);
            minPace = Math.Min(minPace, paceEnd); maxPace = Math.Max(maxPace, paceEnd);
        }

        Assert.Multiple(() =>
        {
            Assert.That(maxInstant - minInstant, Is.GreaterThan(10 * 60), "the old estimate's swing");
            Assert.That(maxPace - minPace, Is.LessThan(60), "at the job's pace");
        });
        TestContext.Out.WriteLine($"end time swing: speed x width {(maxInstant - minInstant) / 60:F1} min, job pace {(maxPace - minPace):F0} s");
    }
}
