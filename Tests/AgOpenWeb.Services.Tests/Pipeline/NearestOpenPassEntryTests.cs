// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;

using Microsoft.Extensions.Logging.Abstractions;

using NSubstitute;

using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// AutoSteer engaged in the headland with the U-turn skip mode "Ignore worked tracks" joins the
/// nearest pass still to do that the way through the headland reaches straight, not the pass under
/// the tractor (fork only). Renato on Tapada da Casa, with half the field worked one pass in two:
/// "go to the nearest clean pass you can get onto the line well; if it means going in very crooked,
/// avoid that one". Through the real GPS cycle: the field is 200 × 300 m with a 20 m headland, the
/// AB line runs north at <see cref="PassE"/>, the implement is 6 m, and the job's map is painted
/// pass by pass.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class NearestOpenPassEntryTests
{
    private const double Wheelbase = 2.5;
    private const double SpeedKmh = 8;
    private const double PassE = 40;
    private const double Width = 6;

    private readonly Wgs84 _origin = new(43.7128, -74.006);
    private LocalPlane _plane = null!;
    private PipelineIntents _intents = null!;
    private GpsService _gpsService = null!;
    private CoverageMapService _coverage = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;
    private ConfigurationStore _config = null!;
    private Models.Track.Track _track = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _config = ConfigurationStore.Instance;
        _config.Vehicle.AntennaPivot = 0;
        _config.Vehicle.AntennaOffset = 0;
        _config.Vehicle.AntennaHeight = 0;
        _config.Vehicle.Wheelbase = Wheelbase;
        _config.Tool.Width = Width;
        _config.NumSections = 1;
        _config.Tool.SetSectionWidth(0, 600);
        _config.Tool.Overlap = 0;
        _config.Guidance.UTurnRadius = 6;
        _config.Guidance.UTurnDistanceFromBoundary = 1;
        _config.Guidance.LineEntryMode = LineEntryMode.Nearest; // Renato's: the clean pass does not depend on it

        _gpsService = new GpsService();
        _gpsService.Start();
        var toolPosition = new ToolPositionService(_config);
        _coverage = new CoverageMapService(_config);
        _coverage.SetFieldBounds(-120, 120, -30, 310);
        var sectionControl = new SectionControlService(toolPosition, _coverage, _config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gpsService, _config);
        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));
        _intents = new PipelineIntents();
        _pipeline = new GpsPipelineService(
            _gpsService, toolPosition, new TrackGuidanceService(),
            sectionControl, _coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    new Geometry.PolygonOffsetService(), _config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, _config),
                NullLogger<YouTurnStateMachine>.Instance, _config),
            Substitute.For<IAudioService>(),
            _intents,
            headingFusion,
            NullLogger<GpsPipelineService>.Instance,
            _config,
            new PositionEstimator());

        _plane = new LocalPlane(_origin, new SharedFieldProperties());
        _pipeline.SetLocalPlane(_plane);
        _pipeline.SynchronousMode = true;
        _pipeline.Start();
        _results = new List<GpsCycleResult>();
        _pipeline.CycleCompleted += r => _results.Add(r);
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.Stop();
        _gpsService.Stop();
    }

    /// <summary>The field, the headland line 20 m in, the AB line at <see cref="PassE"/> running
    /// north with the tractor on <paramref name="pass"/>; the skip mode; AutoSteer not engaged yet.</summary>
    private void OpenField(bool skipWorked, int pass = 0, bool hard = false)
    {
        var outer = new BoundaryPolygon
        {
            Points = new List<BoundaryPoint> { new(-100, -10, 0), new(100, -10, 0), new(100, 290, 0), new(-100, 290, 0) },
            IsHard = hard,
        };
        _pipeline.SetBoundary(new Boundary { OuterBoundary = outer });
        _pipeline.SetHeadlandLine(new List<Vec3>
        {
            new(-80, 10, 0), new(80, 10, 0), new(80, 270, 0), new(-80, 270, 0),
        });
        _track = Models.Track.Track.FromABLine("AB", new Vec3(PassE, -10, 0), new Vec3(PassE, 290, 0));
        _pipeline.SetActiveTrack(_track, passNumber: pass, nudgeOffset: 0);
        _pipeline.SetYouTurnConfig(uTurnSkipRows: 1, isSkipWorkedMode: skipWorked, headlandCalculatedWidth: 20, headlandDistance: 20);
    }

    /// <summary>The centre of pass <paramref name="pass"/> (east, m).</summary>
    private double PassCentre(int pass) => PassE + Models.Track.PassGeometry.Offset(_track, pass, Width);

    /// <summary>Paint the passes on the job's map across the cultivated area, as a job would.</summary>
    private void Paint(params int[] passes)
    {
        foreach (int pass in passes)
        {
            double c = PassCentre(pass);
            _coverage.StartMapping(0, new Vec2(c - Width / 2, 10), new Vec2(c + Width / 2, 10));
            for (double n = 11; n <= 270; n += 1)
                _coverage.AddCoveragePoint(0, new Vec2(c - Width / 2, n), new Vec2(c + Width / 2, n));
            _coverage.StopMapping(0);
        }
    }

    private GpsCycleResult Cycle(double e, double n, double headingRad)
    {
        var w = _plane.ConvertGeoCoordToWgs84(new GeoCoord(n, e));
        _gpsService.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position
            {
                Latitude = w.Latitude, Longitude = w.Longitude,
                Heading = headingRad * 180.0 / Math.PI, Speed = SpeedKmh / 3.6, // m/s
            },
            FixQuality = 4,
            IsValid = true,
        });
        return _results[^1];
    }

    /// <summary>The pass picked with AutoSteer off before it was engaged (at the look-ahead point,
    /// as AgOpenGPS).</summary>
    private int _passBefore;

    /// <summary>Engage AutoSteer with the tractor at (e, n) heading <paramref name="headingDeg"/>.</summary>
    private GpsCycleResult Engage(double e, double n, double headingDeg)
    {
        // AutoSteer off: the pass shown is picked.
        _passBefore = Cycle(e, n, headingDeg * Math.PI / 180).Guidance!.HowManyPathsAway;
        _pipeline.SetAutoSteerEngaged(true);
        return Cycle(e, n, headingDeg * Math.PI / 180);
    }

    /// <summary>Drive a bicycle on the cycle's steer angle until the pivot is <paramref name="untilN"/>
    /// north; the pivot's track.</summary>
    private List<Vec3> Drive(double e, double n, double headingDeg, double untilN = 60)
    {
        double h = headingDeg * Math.PI / 180.0, step = SpeedKmh / 3.6 * 0.1;
        var track = new List<Vec3>();
        for (int i = 0; i < 2000 && n < untilN && n > -15; i++)
        {
            var r = Cycle(e, n, h);
            track.Add(new Vec3(e, n, h));
            double steer = r.Guidance!.SteerAngle * Math.PI / 180.0;
            h += step / Wheelbase * Math.Tan(steer);
            e += Math.Sin(h) * step;
            n += Math.Cos(h) * step;
        }
        return track;
    }

    private static bool InCrop(Vec3 p) => Math.Abs(p.Easting) < 80 && p.Northing > 10 && p.Northing < 270;

    [Test]
    public void On_a_worked_pass_it_joins_the_nearest_pass_still_to_do()
    {
        OpenField(skipWorked: true);
        Paint(-1, 0, 1);
        double c0 = PassCentre(0);

        var first = Engage(c0, 0, 90); // in the south headland on pass 1R, heading east

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(2), "3R, the nearest pass still to do ahead");
            Assert.That(first.PassNotice, Does.Contain("3R"));
            Assert.That(first.LineEntryPath, Is.Not.Null, "the way through the headland is driven");
            Assert.That(first.LineEntryPath![^1].Easting, Is.EqualTo(PassCentre(2)).Within(0.05));
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False);
        });

        var track = Drive(c0, 0, 90);
        var inCrop = track.Where(InCrop).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(inCrop, Is.Not.Empty);
            Assert.That(inCrop.Max(p => Math.Abs(p.Easting - PassCentre(2))), Is.LessThan(0.5),
                "in the crop only on 3R, straight");
            Assert.That(_results[^1].Guidance!.HowManyPathsAway, Is.EqualTo(2), "and stays on it");
        });
    }

    [Test]
    public void With_Ask_the_way_to_the_pass_chosen_is_offered()
    {
        _config.Guidance.LineEntryMode = LineEntryMode.Ask;
        OpenField(skipWorked: true);
        Paint(-1, 0, 1);

        var first = Engage(PassCentre(0), 0, 90);

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(2));
            Assert.That(first.LineEntryOfferPass, Is.EqualTo("3R"), "offered, as the operator asked to be");
        });
        _intents.RequestLineEntryAnswer(take: true);
        var taken = Cycle(PassCentre(0) + 0.2, 0, Math.PI / 2);
        Assert.Multiple(() =>
        {
            Assert.That(taken.LineEntryOfferPass, Is.Null);
            Assert.That(taken.LineEntryPath![^1].Easting, Is.EqualTo(PassCentre(2)).Within(0.05), "and driven when taken");
        });
    }

    [Test]
    public void Switched_off_on_the_Fork_Extras_page_the_pass_under_the_tractor_is_kept_as_official()
    {
        // Fork Extras › The U-turn tab's extras off: no pass still to do joined from the headland.
        _config.ForkExtras.Off = ForkExtra.UTurnExtras;
        OpenField(skipWorked: true);
        Paint(-1, 0, 1);

        var first = Engage(PassCentre(0), 0, 90);

        Assert.Multiple(() =>
        {
            Assert.That(_passBefore, Is.AnyOf(0, 1), "a worked pass");
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(_passBefore), "the pass under the tractor");
            Assert.That(first.LineEntryPath, Is.Null, "the nearest point");
            Assert.That(first.PassNotice, Is.Null);
            Assert.That(first.LineEntryNotice, Is.Null);
        });
    }

    [Test]
    public void Without_ignore_worked_tracks_the_pass_under_the_tractor_is_kept()
    {
        OpenField(skipWorked: false);
        Paint(-1, 0, 1);

        var first = Engage(PassCentre(0), 0, 90);

        Assert.Multiple(() =>
        {
            Assert.That(_passBefore, Is.AnyOf(0, 1), "a worked pass");
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(_passBefore));
            Assert.That(first.LineEntryPath, Is.Null, "Nearest point, as before");
            Assert.That(first.PassNotice, Is.Null);
        });
    }

    [Test]
    public void On_the_line_of_a_pass_still_to_do_nothing_changes()
    {
        OpenField(skipWorked: true);
        Paint(-1, 1);

        var first = Engage(PassCentre(0), 0, 0); // on 1R, heading along it into the field

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(0));
            Assert.That(first.LineEntryPath, Is.Null);
            Assert.That(first.PassNotice, Is.Null);
        });
    }

    [Test]
    public void Lined_up_on_a_pass_in_the_headland_band_the_pass_is_kept()
    {
        // Renato on Couto da Ribeira (10 Dec 2026): lined up on a pass that runs in the headland band
        // along the fence its whole length, AutoSteer engaged and jumped four passes over to the
        // nearest pass that enters the crop (12 m across). The east edge of the crop here is 30 m in
        // up to 100 m north and 14 m in after: 9R stays in the headland band, 8R enters the crop at
        // 100 m, an easy way from where the tractor is. On 9R, heading along it, 9R is kept.
        OpenField(skipWorked: true);
        _pipeline.SetHeadlandLine(new List<Vec3>
        {
            new(-80, 10, 0), new(70, 10, 0), new(70, 100, 0), new(86, 100, 0), new(86, 270, 0), new(-80, 270, 0),
        });
        double c8 = PassCentre(8), c7 = PassCentre(7);
        Assume.That(c8, Is.GreaterThan(86).And.LessThan(97), "9R in the headland band its whole length");
        Assume.That(c7, Is.GreaterThan(70).And.LessThan(86), "8R enters the crop at 100 m");

        var first = Engage(c8, 50, 0);

        Assert.Multiple(() =>
        {
            Assert.That(_passBefore, Is.EqualTo(8));
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(8), "the pass the tractor is on");
            Assert.That(first.LineEntryPath, Is.Null, "no way to another pass");
            Assert.That(first.PassNotice, Is.Null);
            Assert.That(first.LineEntryNotice, Is.Null);
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False, first.DisengageReason);
        });
        var track = Drive(c8, 50, 0, untilN: 90);
        Assert.That(track.Max(p => Math.Abs(p.Easting - c8)), Is.LessThan(0.2), "driven straight on along 9R");
    }

    [Test]
    public void On_an_open_curves_steered_run_on_in_the_headland_band_the_pass_is_kept()
    {
        // A curve drawn 50 m long in the east headland band (100 to 150 m north): guidance steers it
        // on 200 m past each end. The tractor 70 m past its end, on it, heading on: the pass is kept.
        // Its run-on not steered was counted from the drawn end, so the pass was dropped (Sourcery on
        // fork #668).
        OpenField(skipWorked: true);
        _track = Models.Track.Track.FromCurve("Curve",
            Enumerable.Range(0, 11).Select(i => new Vec3(90, 100 + 5 * i, 0)).ToList());
        _pipeline.SetActiveTrack(_track, passNumber: 0, nudgeOffset: 0);

        var first = Engage(90, 220, 0);

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(0), "the pass the tractor is on");
            Assert.That(first.LineEntryPath, Is.Null, "no way to another pass");
            Assert.That(first.LineEntryNotice, Is.Null);
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False, first.DisengageReason);
        });
    }

    [Test]
    public void In_the_cultivated_area_the_pass_under_the_tractor_is_kept()
    {
        OpenField(skipWorked: true);
        Paint(-1, 0, 1);

        var first = Engage(PassCentre(0), 50, 0); // mid-field on worked 1R

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(0));
            Assert.That(first.LineEntryPath, Is.Null);
        });
    }

    [TestCase(LineEntryMode.Nearest)]
    [TestCase(LineEntryMode.Ask)]
    [TestCase(LineEntryMode.PassStart)]
    public void Lined_up_at_an_angle_near_the_crop_the_pass_is_kept(LineEntryMode mode)
    {
        // Renato on Tapada da Casa (15 Dec 2026): turned towards the next pass, 23 to 36 degrees off
        // it and 6 to 10 m before the crop, he engaged AutoSteer; no way in fitted at the 8 m radius
        // with the hard fence behind, so AutoSteer joined a pass 1 to 6 over, and he steered back
        // and engaged again, several times. Here 3R is 35 degrees off, 6 m before the crop; the crop
        // edge slants back east of it, so a pass further east has room for a way (6R did).
        _config.Guidance.LineEntryMode = mode;
        _config.Guidance.UTurnRadius = 8;
        _config.Guidance.UTurnDistanceFromBoundary = 3.3;
        OpenField(skipWorked: true, hard: true);
        double c2 = PassCentre(2);
        _pipeline.SetHeadlandLine(new List<Vec3>
        {
            new(-80, 10, 0), new(c2, 10, 0), new(80, 10 + (80 - c2) * 0.7, 0), new(80, 270, 0), new(-80, 270, 0),
        });
        Paint(-1, 0, 1);

        var first = Engage(c2 - 1.5, 4, 35);

        Assert.Multiple(() =>
        {
            Assert.That(_passBefore, Is.EqualTo(2), "the pass shown is 3R");
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(2), "the pass the tractor is lined up on");
            Assert.That(first.PassNotice, Is.Null, "no other pass joined");
            Assert.That(first.LineEntryPath, Is.Null, "no way in fits: the nearest point");
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False, first.DisengageReason);
        });
        if (mode != LineEntryMode.Nearest)
            Assert.That(first.LineEntryNotice, Does.Contain("3R"), "no way to its start, as without the skip mode");

        var track = Drive(c2 - 1.5, 4, 35);
        Assert.That(track.Where(p => p.Northing > 40).Max(p => Math.Abs(p.Easting - c2)), Is.LessThan(0.3),
            "on 3R in the crop");
    }

    [Test]
    public void Lined_up_on_a_worked_pass_the_pass_is_kept()
    {
        // Lined up on a pass already sown (Couto da Ribeira 10 Dec 2026, 10R; Tapada da Casa 15 Dec,
        // 55R and 57R): it is the operator's choice, worked or not.
        OpenField(skipWorked: true);
        Paint(-1, 0, 1);
        double c0 = PassCentre(0);

        var first = Engage(c0 + 0.5, 0, 15);

        Assert.Multiple(() =>
        {
            Assert.That(_passBefore, Is.EqualTo(0));
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(0), "1R, worked, lined up on");
            Assert.That(first.PassNotice, Is.Null);
            Assert.That(first.LineEntryPath, Is.Null);
            Assert.That(first.LineEntryNotice, Is.Null);
        });
    }

    [Test]
    public void More_than_45_degrees_off_a_worked_pass_the_nearest_pass_still_to_do_is_joined()
    {
        // Crossing the passes, the tractor is lined up on none: the nearest clean pass, as before.
        OpenField(skipWorked: true);
        Paint(-1, 0, 1);
        double c0 = PassCentre(0);

        var first = Engage(c0, 0, 60);

        Assert.Multiple(() =>
        {
            Assert.That(_passBefore, Is.EqualTo(0), "the worked pass 1R");
            // 2L and 3R are both two passes over; the search takes 2L here, as it did before lined up was looked at.
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(-2), "2L, the nearest still to do");
            Assert.That(first.PassNotice, Does.Contain("2L, the nearest one still to do"));
        });
    }

    [Test]
    public void A_pass_still_to_do_that_would_be_entered_crooked_is_passed_over()
    {
        // Heading east 4 m from the headland line, 3R is just ahead: no room to get straight on it
        // before the crop. The next one still to do further east is reached straight.
        OpenField(skipWorked: true);
        Paint(-1, 0, 1, 3);
        double c0 = PassCentre(0);

        var first = Engage(c0, 6, 90);

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.Not.EqualTo(2), "3R would be entered crooked");
            Assert.That(first.Guidance!.HowManyPathsAway, Is.Not.AnyOf(-1, 0, 1, 3), "never onto a worked pass");
            Assert.That(first.LineEntryPath, Is.Not.Null);
        });
        int chosen = first.Guidance!.HowManyPathsAway;
        var track = Drive(c0, 6, 90);
        Assert.That(track.Where(InCrop).Max(p => Math.Abs(p.Easting - PassCentre(chosen))), Is.LessThan(0.5),
            "in the crop only on the pass chosen, straight");
    }

    [Test]
    public void With_no_pass_still_to_do_nearby_it_says_so_and_keeps_the_pass()
    {
        OpenField(skipWorked: true);
        Paint(Enumerable.Range(-9, 19).ToArray());

        var first = Engage(PassCentre(0), 0, 90);

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.EqualTo(_passBefore));
            Assert.That(first.LineEntryNotice, Does.Contain("No pass still to do near here"));
        });
    }

    [Test]
    public void Facing_a_hard_fence_it_turns_round_onto_a_pass_still_to_do()
    {
        // Tapada da Casa: engaged in the headland facing the fence on a worked pass. The way turns
        // the tractor round to the nearest pass still to do instead of AutoSteer going off.
        OpenField(skipWorked: true, hard: true);
        Paint(-1, 0, 1);

        var first = Engage(PassCentre(0), 5, 180);

        Assert.Multiple(() =>
        {
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False, first.DisengageReason);
            Assert.That(first.Guidance!.HowManyPathsAway, Is.Not.AnyOf(-1, 0, 1));
            Assert.That(first.LineEntryPath, Is.Not.Null);
        });
    }

    [Test]
    public void A_pass_whose_piece_on_this_side_of_a_bay_is_done_is_passed_over()
    {
        // The snake's rule for a pass a bay cuts (official #815, Baetas): its piece on this side is
        // worked, though the pass is still to do on the whole. Joining it drove that piece again and
        // stopped at the bay. A bay in from the east fence between 40 and 60 m north, its tip just
        // west of 3R: 3R and the passes east of it have a 30 m piece in the south.
        OpenField(skipWorked: true);
        double tip = PassCentre(2) - 2;
        _pipeline.SetHeadlandLine(new List<Vec3>
        {
            new(-80, 10, 0), new(80, 10, 0), new(80, 40, 0), new(tip, 40, 0), new(tip, 60, 0), new(80, 60, 0),
            new(80, 270, 0), new(-80, 270, 0),
        });
        Paint(-1, 0, 1);
        double c2 = PassCentre(2);
        _coverage.StartMapping(0, new Vec2(c2 - Width / 2, 10), new Vec2(c2 + Width / 2, 10));
        for (double n = 11; n <= 40; n += 1)
            _coverage.AddCoveragePoint(0, new Vec2(c2 - Width / 2, n), new Vec2(c2 + Width / 2, n));
        _coverage.StopMapping(0);

        var first = Engage(PassCentre(0), 0, 90); // in the south headland on 1R, heading east

        Assert.Multiple(() =>
        {
            Assert.That(first.Guidance!.HowManyPathsAway, Is.Not.AnyOf(-1, 0, 1, 2),
                "not 3R: its piece south of the bay is done");
            Assert.That(first.LineEntryPath, Is.Not.Null);
        });
    }
}
