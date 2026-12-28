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
/// AutoSteer joining a new line with the tractor in the headland (U-turn settings › Joining a new
/// line in the headland; fork only), through the real GPS cycle: Start of the pass drives the way
/// through the headland and puts the tractor on the pass before the crop, Ask offers it with the
/// approach sound and two buttons, Nearest point (the default) does what it always did. The field
/// is 200 × 300 m with a 20 m headland; the tractor starts in the south headland heading east,
/// the pass 40 m east of it runs north.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class LineEntryPipelineTests
{
    private const double Wheelbase = 2.5;
    private const double SpeedKmh = 8;
    private const double PassE = 40;

    /// <summary>Where pass 0 (1R) runs, as the pass model puts it beside the AB line at
    /// <see cref="PassE"/>.</summary>
    private double _passLineE;

    private readonly Wgs84 _origin = new(43.7128, -74.006);
    private LocalPlane _plane = null!;
    private PipelineIntents _intents = null!;
    private IAudioService _audio = null!;
    private GpsService _gpsService = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;
    private ConfigurationStore _config = null!;
    private HookedGuidance _lineGuidance = null!;

    /// <summary>The real line guidance, with a look at what each call is given (and a moment, part way through a GPS
    /// cycle, for a test to do what the host loop does then).</summary>
    private sealed class HookedGuidance : ITrackGuidanceService
    {
        private readonly TrackGuidanceService _real = new();
        public Action<AgOpenWeb.Models.Track.TrackGuidanceInput>? Before;
        public AgOpenWeb.Models.Track.TrackGuidanceOutput CalculateGuidance(AgOpenWeb.Models.Track.TrackGuidanceInput input)
        {
            Before?.Invoke(input);
            return _real.CalculateGuidance(input);
        }
    }

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _config = ConfigurationStore.Instance;
        _config.Vehicle.AntennaPivot = 0;
        _config.Vehicle.AntennaOffset = 0;
        _config.Vehicle.AntennaHeight = 0;
        _config.Vehicle.Wheelbase = Wheelbase;
        _config.Tool.Width = 6;
        _config.NumSections = 1;
        _config.Tool.SetSectionWidth(0, 600);
        _config.Tool.Overlap = 0;
        _config.Guidance.UTurnRadius = 6;
        _config.Guidance.UTurnDistanceFromBoundary = 1;

        _gpsService = new GpsService();
        _gpsService.Start();
        var toolPosition = new ToolPositionService(_config);
        var coverage = new CoverageMapService(_config);
        var sectionControl = new SectionControlService(toolPosition, coverage, _config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gpsService, _config);
        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));
        _intents = new PipelineIntents();
        _audio = Substitute.For<IAudioService>();
        _lineGuidance = new HookedGuidance();
        _pipeline = new GpsPipelineService(
            _gpsService, toolPosition, _lineGuidance,
            sectionControl, coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    new Geometry.PolygonOffsetService(), _config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, _config),
                NullLogger<YouTurnStateMachine>.Instance, _config),
            _audio,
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

    /// <summary>The field, the headland line <paramref name="headland"/> m in, and the track at
    /// <see cref="PassE"/> running north; AutoSteer engaged.</summary>
    private Models.Track.Track _track = null!;

    private void OpenField(LineEntryMode mode, double headland = 20, bool hard = false, double trackE = PassE,
        List<Vec3>? headlandLine = null)
    {
        _config.Guidance.LineEntryMode = mode;
        var outer = new BoundaryPolygon
        {
            Points = new List<BoundaryPoint> { new(-100, -10, 0), new(100, -10, 0), new(100, 290, 0), new(-100, 290, 0) },
            IsHard = hard,
        };
        _pipeline.SetBoundary(new Boundary { OuterBoundary = outer });
        _pipeline.SetHeadlandLine(headlandLine ?? new List<Vec3>
        {
            new(-100 + headland, -10 + headland, 0), new(100 - headland, -10 + headland, 0),
            new(100 - headland, 290 - headland, 0), new(-100 + headland, 290 - headland, 0),
        });
        var track = _track = Models.Track.Track.FromABLine("AB", new Vec3(trackE, -10, 0), new Vec3(trackE, 290, 0));
        _passLineE = trackE + Models.Track.PassGeometry.Offset(track, 0, 6);
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(true);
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

    /// <summary>Drive a bicycle on the cycle's steer angle from (0, 0) until the pivot is
    /// <paramref name="untilN"/> north (or has left the field); the pivot's track.</summary>
    private List<Vec3> Drive(double headingDeg, double untilN = 40)
    {
        double e = 0, n = 0, h = headingDeg * Math.PI / 180.0, step = SpeedKmh / 3.6 * 0.1;
        var track = new List<Vec3>();
        for (int i = 0; i < 1000 && n < untilN && n > -15; i++)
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
    public void Start_of_the_pass_drives_through_the_headland_onto_the_pass()
    {
        OpenField(LineEntryMode.PassStart);
        var first = Cycle(0, 0, 70 * Math.PI / 180);
        Assert.That(first.LineEntryPath, Is.Not.Null, "the way is planned when AutoSteer is engaged");
        Assert.That(first.LineEntryOfferPass, Is.Null, "driven, not offered");
        Assert.That(first.LineEntryPath![^1].Easting, Is.EqualTo(_passLineE).Within(0.05));

        var track = Drive(70);

        var inCrop = track.Where(InCrop).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(inCrop, Is.Not.Empty);
            Assert.That(inCrop.Max(p => Math.Abs(p.Easting - _passLineE)), Is.LessThan(0.5),
                "in the crop only on the pass");
            var atLine = inCrop[0];
            Assert.That(Math.Abs(atLine.Heading) * 180 / Math.PI, Is.LessThan(8).Or.GreaterThan(352),
                "heading along the pass at the headland line");
            Assert.That(track.Min(p => p.Northing), Is.GreaterThan(-10), "inside the field");
            Assert.That(_results[^1].LineEntryPath, Is.Null, "the line steers once on the pass");
        });
    }

    [Test]
    public void A_tuning_runs_trial_values_do_not_steer_the_way_onto_the_pass([Values] bool stanley)
    {
        // Tune on the line tries its values through the gains override. The way onto a pass is
        // steered like a U-turn, and both read the operator's own values: a trial's look-ahead
        // hold of 6 (or its Stanley gains) steered them for the cycle before the run ended.
        _config.Guidance.IsPurePursuit = !stanley;
        OpenField(LineEntryMode.PassStart);
        var own = Cycle(0, 0, Math.PI / 2);
        Assert.That(own.LineEntryPath, Is.Not.Null, "the scenario: the way is driven");
        double ownSteer = own.Guidance!.SteerAngle;

        TearDown();
        SetUp();
        _config.Guidance.IsPurePursuit = !stanley;
        OpenField(LineEntryMode.PassStart);
        _pipeline.SetGuidanceGainsOverride(new AgOpenWeb.Models.Pipeline.GuidanceGainsOverride(
            LookAheadHold: 6.0, StanleyDistanceGain: 3.5, StanleyHeadingGain: 0.2));
        var tried = Cycle(0, 0, Math.PI / 2);
        Assert.That(tried.LineEntryPath, Is.Not.Null);
        Assert.That(tried.Guidance!.SteerAngle, Is.EqualTo(ownSteer).Within(1e-9));
    }

    [Test]
    public void A_tuning_run_trying_the_other_way_of_steering_does_not_steer_the_way_onto_the_pass([Values] bool stanley)
    {
        // Tune on the line comparing Pure Pursuit and Stanley (fork only, 5 Dec 2026) tries the way the operator does
        // not use through the override too: the way onto a pass is still steered his way, with his values.
        _config.Guidance.IsPurePursuit = !stanley;
        OpenField(LineEntryMode.PassStart);
        double ownSteer = Cycle(0, 0, Math.PI / 2).Guidance!.SteerAngle;

        TearDown();
        SetUp();
        _config.Guidance.IsPurePursuit = !stanley;
        OpenField(LineEntryMode.PassStart);
        var g = _config.Guidance;
        _pipeline.SetGuidanceGainsOverride(new AgOpenWeb.Models.Pipeline.GuidanceGainsOverride(
            g.GoalPointLookAheadHold, g.StanleyDistanceErrorGain, g.StanleyHeadingErrorGain, Stanley: !stanley));
        var tried = Cycle(0, 0, Math.PI / 2);
        Assert.That(tried.LineEntryPath, Is.Not.Null, "the scenario: the way is driven");
        Assert.That(tried.Guidance!.SteerAngle, Is.EqualTo(ownSteer).Within(1e-9));
    }

    /// <summary>The steer angle on the line, 0.4 m right of the pass in the crop heading north, steered by
    /// <paramref name="settingStanley"/> with the override <paramref name="overrideStanley"/> (none when null).</summary>
    private double SteerOnTheLine(bool settingStanley, bool? overrideStanley)
    {
        TearDown();
        SetUp();
        _config.Guidance.IsPurePursuit = !settingStanley;
        _config.Guidance.GoalPointLookAheadHold = 3.0;
        _config.Guidance.StanleyDistanceErrorGain = 1.2;
        _config.Guidance.StanleyHeadingErrorGain = 1.0;
        OpenField(LineEntryMode.Nearest);
        if (overrideStanley != null)
            _pipeline.SetGuidanceGainsOverride(new AgOpenWeb.Models.Pipeline.GuidanceGainsOverride(3.0, 1.2, 1.0, overrideStanley));
        GpsCycleResult r = null!;
        for (int i = 0; i < 3; i++)
            r = Cycle(_passLineE + 0.4, 100 + i * 0.2, 0.05);
        Assert.That(r.LineEntryPath, Is.Null, "the scenario: on the line, no way onto it");
        return r.Guidance!.SteerAngle;
    }

    [Test]
    public void A_tuning_runs_way_of_steering_steers_the_line([Values] bool operatorStanley)
    {
        // The other way's values tried steer the line by that way, whatever the operator's setting says.
        double asOther = SteerOnTheLine(!operatorStanley, null);
        double own = SteerOnTheLine(operatorStanley, null);
        double tried = SteerOnTheLine(operatorStanley, !operatorStanley);
        Assert.That(Math.Abs(asOther - own), Is.GreaterThan(0.5), "the scenario: the two ways steer differently here");
        Assert.That(tried, Is.EqualTo(asOther).Within(1e-9), "steered as the other way");
        Assert.That(SteerOnTheLine(operatorStanley, operatorStanley), Is.EqualTo(own).Within(1e-9), "its own way, as before");
    }

    [Test]
    public void A_tuning_run_that_swaps_its_gains_part_way_through_a_cycle_steers_the_whole_cycle_by_one_of_them(
        [Values] bool operatorStanley)
    {
        // The run swaps the override on the host loop while the GPS cycle works out its guidance on its own thread.
        // The cycle read the way of steering and each gain one by one, so a swap between two reads gave it the way of
        // one and the rest of another: here the swap comes as the line's guidance is asked, and the goal marker,
        // read after it, was the new way's (none for a line Pure Pursuit steered, one for a line Stanley did).
        SteerOnTheLine(operatorStanley, null);
        var other = new AgOpenWeb.Models.Pipeline.GuidanceGainsOverride(3.0, 1.2, 1.0, Stanley: !operatorStanley);
        AgOpenWeb.Models.Track.TrackGuidanceInput? swapped = null, next = null;
        _lineGuidance.Before = input =>
        {
            if (swapped == null)
            {
                swapped = input;
                _pipeline.SetGuidanceGainsOverride(other);
            }
            else
                next ??= input;
        };
        var during = Cycle(_passLineE + 0.4, 100.6, 0.05);
        var after = Cycle(_passLineE + 0.4, 100.8, 0.05);

        Assert.That(swapped, Is.Not.Null, "the scenario: the line's guidance was asked in that cycle");
        Assert.That(swapped!.UseStanley, Is.EqualTo(operatorStanley), "steered the operator's way: the swap came after");
        Assert.That(during.Guidance!.HasGoalPoint, Is.EqualTo(!operatorStanley),
            "the goal marker is the one of the way that steered this cycle");
        Assert.That(next, Is.Not.Null);
        Assert.That(next!.UseStanley, Is.EqualTo(!operatorStanley), "the next cycle steers the other way");
        Assert.That(after.Guidance!.HasGoalPoint, Is.EqualTo(operatorStanley));
    }

    [Test]
    public void Nearest_point_joins_the_line_as_before()
    {
        OpenField(LineEntryMode.Nearest);
        var first = Cycle(0, 0, 70 * Math.PI / 180);
        Assert.That(first.LineEntryPath, Is.Null);

        var track = Drive(70);

        Assert.That(track.Where(InCrop).Max(p => Math.Abs(p.Easting - _passLineE)), Is.GreaterThan(0.5),
            "the default joins at the nearest point, into the crop off the pass (why the option exists)");
        Assert.That(Math.Abs(track[^1].Easting - _passLineE), Is.LessThan(0.5), "and it does join the line: steered to it, not straight on");
        _audio.DidNotReceive().Play(SoundEffect.YouTurnApproach);
    }

    [TestCase(LineEntryMode.PassStart)]
    [TestCase(LineEntryMode.Ask)]
    public void Switched_off_on_the_Fork_Extras_page_the_nearest_point_as_official(LineEntryMode mode)
    {
        // Fork Extras › The U-turn tab's extras off: the operator's choice is kept and not used.
        _config.ForkExtras.Off = ForkExtra.UTurnExtras;
        OpenField(mode);
        var first = Cycle(0, 0, 70 * Math.PI / 180);
        Assert.Multiple(() =>
        {
            Assert.That(first.LineEntryPath, Is.Null, "no way planned");
            Assert.That(first.LineEntryOfferPass, Is.Null, "none offered");
        });

        var track = Drive(70);

        Assert.Multiple(() =>
        {
            Assert.That(track.Where(InCrop).Max(p => Math.Abs(p.Easting - _passLineE)), Is.GreaterThan(0.5),
                "joined at the nearest point, into the crop off the pass");
            Assert.That(Math.Abs(track[^1].Easting - _passLineE), Is.LessThan(0.5), "and on the line");
            Assert.That(_config.Guidance.LineEntryMode, Is.EqualTo(mode), "the choice is kept");
        });
        _audio.DidNotReceive().Play(SoundEffect.YouTurnApproach);
    }

    [Test]
    public void Ask_offers_the_way_and_the_operator_takes_it()
    {
        OpenField(LineEntryMode.Ask);
        var first = Cycle(0, 0, Math.PI / 2);
        Assert.Multiple(() =>
        {
            Assert.That(first.LineEntryOfferPass, Is.EqualTo("1R"), "offered for pass 1R");
            Assert.That(first.LineEntryPath, Is.Not.Null, "the way offered is drawn");
        });
        _audio.Received(1).Play(SoundEffect.YouTurnApproach);

        _intents.RequestLineEntryAnswer(take: true);
        var taken = Cycle(0.2, 0, Math.PI / 2);
        Assert.Multiple(() =>
        {
            Assert.That(taken.LineEntryOfferPass, Is.Null, "answered");
            Assert.That(taken.LineEntryPath, Is.Not.Null, "and driven");
            Assert.That(taken.LineEntryPath?[0].Easting, Is.EqualTo(0.2).Within(1e-6), "planned again from where the tractor is now");
            Assert.That(first.LineEntryPath![0].Easting, Is.EqualTo(0).Within(1e-6), "the way offered started where it was then");
        });
    }

    [Test]
    public void An_answer_in_the_cycle_the_line_moved_a_pass_is_not_taken_for_the_new_offer()
    {
        // The operator taps "take" for the way to pass 1R as the line is moved a pass: the offer he
        // answered is gone, and the one made for the next pass in that cycle is a new question.
        OpenField(LineEntryMode.Ask);
        Assert.That(Cycle(0, 0, Math.PI / 2).LineEntryOfferPass, Is.EqualTo("1R"));

        _intents.RequestGuidanceSnap(left: false);
        _intents.RequestLineEntryAnswer(take: true);
        var moved = Cycle(0.2, 0, Math.PI / 2);

        Assert.That(moved.LineEntryOfferPass, Is.Not.Null.And.Not.EqualTo("1R"), "the new pass is offered, not driven");
        Assert.That(Math.Abs(moved.LineEntryPath![^1].Easting - _passLineE), Is.EqualTo(6).Within(0.05), "the way drawn is the offer for the pass beside it");
        var next = Cycle(0.4, 0, Math.PI / 2);
        Assert.That(next.LineEntryOfferPass, Is.EqualTo(moved.LineEntryOfferPass), "still offered: nothing was taken");
    }

    [Test]
    public void A_manual_U_turn_ends_the_offer_and_an_answer_with_it_takes_nothing()
    {
        OpenField(LineEntryMode.Ask);
        Assert.That(Cycle(0, 0, Math.PI / 2).LineEntryOfferPass, Is.EqualTo("1R"));

        _intents.RequestManualYouTurn(turnLeft: true);
        _intents.RequestLineEntryAnswer(take: true);
        var after = Cycle(0.2, 0, Math.PI / 2);

        Assert.Multiple(() =>
        {
            Assert.That(after.LineEntryOfferPass, Is.Null, "the offer is gone, whether the turn was made or refused");
            Assert.That(after.LineEntryPath, Is.Null, "and the way is not driven over the operator's turn");
        });
        Assert.That(Cycle(0.4, 0, Math.PI / 2).LineEntryOfferPass, Is.Null);
    }

    [Test]
    public void The_track_edited_while_the_way_is_driven_plans_the_way_to_the_line_as_it_is_now()
    {
        // Reference Line Nudge: the same track, its points replaced 2 m to the east. The way to the
        // old line ended beside the new one.
        OpenField(LineEntryMode.PassStart);
        var first = Cycle(0, 0, Math.PI / 2);
        Assert.That(first.LineEntryPath![^1].Easting, Is.EqualTo(_passLineE).Within(0.05));

        _track.Points = _track.Points.Select(p => new Vec3(p.Easting + 2, p.Northing, p.Heading)).ToList();
        var moved = Cycle(0.2, 0, Math.PI / 2);

        Assert.That(moved.LineEntryPath, Is.Not.Null);
        Assert.That(moved.LineEntryPath![^1].Easting, Is.EqualTo(_passLineE + 2).Within(0.05));
    }

    [Test]
    public void Ask_keeps_the_nearest_point_when_the_operator_says_so()
    {
        OpenField(LineEntryMode.Ask);
        Cycle(0, 0, Math.PI / 2);
        _intents.RequestLineEntryAnswer(take: false);
        var kept = Cycle(0.2, 0, Math.PI / 2);
        Assert.Multiple(() =>
        {
            Assert.That(kept.LineEntryOfferPass, Is.Null);
            Assert.That(kept.LineEntryPath, Is.Null);
        });
    }

    [Test]
    public void No_room_says_so_once_and_joins_at_the_nearest_point()
    {
        OpenField(LineEntryMode.PassStart, headland: 4);
        var first = Cycle(0, -8, Math.PI / 2);
        var second = Cycle(0.2, -8, Math.PI / 2);
        Assert.Multiple(() =>
        {
            Assert.That(first.LineEntryPath, Is.Null);
            Assert.That(first.LineEntryNotice, Does.Contain("No way through the headland to the start of pass 1R"));
            Assert.That(second.LineEntryNotice, Is.Null, "said once");
        });
    }

    [Test]
    public void Moving_the_line_a_pass_plans_the_way_again()
    {
        OpenField(LineEntryMode.PassStart);
        var first = Cycle(0, 0, Math.PI / 2);
        Assert.That(first.LineEntryPath![^1].Easting, Is.EqualTo(_passLineE).Within(0.05));

        _intents.RequestGuidanceSnap(left: false);
        var moved = Cycle(0.2, 0, Math.PI / 2);
        Assert.That(moved.LineEntryPath, Is.Not.Null);
        Assert.That(moved.LineEntryPath![^1].Easting, Is.EqualTo(_passLineE + 6).Within(0.05), "to the start of the next pass");
    }

    [Test]
    public void A_manual_U_turn_drops_the_way()
    {
        OpenField(LineEntryMode.PassStart);
        Assert.That(Cycle(0, 0, Math.PI / 2).LineEntryPath, Is.Not.Null);
        _intents.RequestManualYouTurn(turnLeft: true);
        Assert.That(Cycle(0.2, 0, Math.PI / 2).LineEntryPath, Is.Null);
    }

    [Test]
    public void AutoSteer_off_drops_the_way()
    {
        OpenField(LineEntryMode.PassStart);
        Assert.That(Cycle(0, 0, Math.PI / 2).LineEntryPath, Is.Not.Null);
        _pipeline.SetAutoSteerEngaged(false);
        Assert.That(Cycle(0.2, 0, Math.PI / 2).LineEntryPath, Is.Null);
    }

    // ── Facing out of the field (Tapada da Casa: AutoSteer engaged in the headland facing the
    // fence took the line out to it) ──

    private const string FaceTheField = "AutoSteer off: the line ahead runs out of the field. Turn the tractor to face the field.";

    [Test]
    public void Engaged_facing_a_hard_fence_AutoSteer_goes_off_and_says_to_face_the_field()
    {
        OpenField(LineEntryMode.Nearest, hard: true);
        var first = Cycle(PassE - 6, 0, Math.PI); // in the south headland, facing south

        Assert.Multiple(() =>
        {
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.True);
            Assert.That(first.DisengageReason, Is.EqualTo(FaceTheField));
        });
        _audio.Received(1).Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void Engaged_facing_the_field_AutoSteer_stays_on()
    {
        OpenField(LineEntryMode.Nearest, hard: true);
        var first = Cycle(PassE - 6, 0, 30 * Math.PI / 180);

        Assert.That(first.AutoSteerDisengagedThisCycle, Is.False);
        _audio.DidNotReceive().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void Facing_a_soft_boundary_AutoSteer_stays_on()
    {
        OpenField(LineEntryMode.Nearest, hard: false);
        var first = Cycle(PassE - 6, 0, Math.PI);

        Assert.That(first.AutoSteerDisengagedThisCycle, Is.False);
    }

    [Test]
    public void Start_of_the_pass_facing_out_turns_round_through_the_headland_when_it_fits()
    {
        // 15 m from the fence, facing it: room for a loop at radius 6 in the 20 m headland.
        OpenField(LineEntryMode.PassStart, hard: true);
        var first = Cycle(0, 5, Math.PI);
        Assert.Multiple(() =>
        {
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False, first.DisengageReason);
            Assert.That(first.LineEntryPath, Is.Not.Null, "the way round to the start of the pass");
            Assert.That(first.LineEntryPath![^1].Easting, Is.EqualTo(_passLineE).Within(0.05));
        });

        var track = DriveFrom(0, 5, 180, untilN: 40);

        var inCrop = track.Where(InCrop).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(inCrop, Is.Not.Empty, "into the field");
            Assert.That(inCrop.Max(p => Math.Abs(p.Easting - _passLineE)), Is.LessThan(0.5), "in the crop only on the pass");
            Assert.That(track.Min(p => p.Northing), Is.GreaterThan(-9), "the fence not reached");
        });
    }

    [Test]
    public void Ask_facing_out_and_keeping_the_nearest_point_goes_off_and_says_to_face_the_field()
    {
        // The way round to the start of the pass is offered; AutoSteer steers the nearest point
        // meanwhile, towards the fence. "Keep" left it steering there: the look at where the line
        // leads was made only in the cycle the line was joined, when the offer stood in for it.
        OpenField(LineEntryMode.Ask, hard: true);
        var first = Cycle(0, 5, Math.PI);
        Assert.Multiple(() =>
        {
            Assert.That(first.LineEntryOfferPass, Is.Not.Null, "the way round is offered");
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.False, "and AutoSteer waits for the answer");
        });

        _intents.RequestLineEntryAnswer(take: false);
        var kept = Cycle(0, 4.8, Math.PI);
        Assert.Multiple(() =>
        {
            Assert.That(kept.AutoSteerDisengagedThisCycle, Is.True);
            Assert.That(kept.DisengageReason, Is.EqualTo(FaceTheField));
        });
    }

    [Test]
    public void Ask_facing_out_and_left_unanswered_goes_off_when_the_offer_runs_out()
    {
        OpenField(LineEntryMode.Ask, hard: true);
        long now = 1_000_000;
        _pipeline.NowMs = () => now;
        Assert.That(Cycle(0, 5, Math.PI).LineEntryOfferPass, Is.Not.Null);

        now += GpsPipelineService.LineEntryOfferMs - 100;
        var waiting = Cycle(0, 4.8, Math.PI);
        Assert.That(waiting.AutoSteerDisengagedThisCycle, Is.False, "still offered");

        now += 200;
        var ranOut = Cycle(0, 4.6, Math.PI);
        Assert.Multiple(() =>
        {
            Assert.That(ranOut.LineEntryOfferPass, Is.Null);
            Assert.That(ranOut.DisengageReason, Is.EqualTo(FaceTheField));
        });
    }

    [Test]
    public void Ask_facing_the_field_and_keeping_the_nearest_point_stays_on()
    {
        // In the south headland heading north-east: the line, driven north, leads into the crop.
        OpenField(LineEntryMode.Ask, hard: true);
        Assert.That(Cycle(0, 0, Math.PI / 3).LineEntryOfferPass, Is.Not.Null);
        _intents.RequestLineEntryAnswer(take: false);
        var kept = Cycle(0.2, 0.1, Math.PI / 3);
        Assert.That(kept.AutoSteerDisengagedThisCycle, Is.False, kept.DisengageReason);
    }

    [Test]
    public void Start_of_the_pass_facing_out_with_no_room_to_turn_goes_off_and_says_to_face_the_field()
    {
        // 3 m from a hard fence, facing it: no way round.
        OpenField(LineEntryMode.PassStart, hard: true);
        var first = Cycle(0, -7, Math.PI);

        Assert.Multiple(() =>
        {
            Assert.That(first.LineEntryPath, Is.Null);
            Assert.That(first.DisengageReason, Is.EqualTo(FaceTheField));
            Assert.That(first.LineEntryNotice, Is.Null, "not \"joining it at the nearest point\"");
        });
    }

    // ── A line along the headland (Tapada da Casa, 23 Nov 2026: pass 13L in the headland band along
    // the west fence, the north fence 155 m ahead, was refused as facing out of the field) ──

    /// <summary>The AB line's east so that pass 0 runs 10 m inside the west fence, in the 20 m
    /// headland band.</summary>
    private static double BandTrackE => BandTrack(10);

    private static double BandTrack(double insideFence) =>
        -100 + insideFence - Models.Track.PassGeometry.Offset(Models.Track.Track.FromABLine("AB", new Vec3(0, -10, 0), new Vec3(0, 290, 0)), 0, 6);

    /// <summary>
    /// The same line where no U-turn can be made at its end: with U-turns on, 9.5 m inside the fence, so
    /// the pass beside it (6 m nearer the fence) has the implement's end 0.5 m from the hard fence, under
    /// the 1 m from boundary. At 10 m that end has the metre and the turn is made
    /// (<c>TurnSeatedBackBesideFenceTests</c>): the line is then not driven to the fence.
    /// </summary>
    private static double BandTrackWithoutUTurn(bool uTurns) => BandTrack(uTurns ? 9.5 : 10);

    [Test]
    public void A_line_along_the_headland_is_driven_and_AutoSteer_goes_off_before_the_fence([Values] bool uTurns)
    {
        OpenField(LineEntryMode.Nearest, hard: true, trackE: BandTrackWithoutUTurn(uTurns));
        _pipeline.SetYouTurnEnabled(uTurns);
        var (track, off) = DriveUntilOff(_passLineE, 40, 0, untilN: 289);

        Assert.Multiple(() =>
        {
            Assert.That(off, Is.Not.Null, "AutoSteer went off");
            Assert.That(off!.DisengageReason, Is.EqualTo(GpsPipelineService.HeadlandPassEndReason));
            Assert.That(track[^1].Northing, Is.InRange(290 - YouTurnPathingService.HeadlandPassStopReach - 2,
                290 - YouTurnPathingService.HeadlandPassStopReach + 2), "the fence about 20 m ahead");
            Assert.That(track.Max(p => Math.Abs(p.Easting - _passLineE)), Is.LessThan(0.5), "on the line all the way");
        });
        // With U-turns on, the U-turn at this end does not fit inside the boundary: told once, with
        // the same sound.
        _audio.Received(uTurns ? 2 : 1).Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void A_line_along_the_headland_with_the_fence_near_ahead_goes_off_and_says_to_face_the_field()
    {
        // 40 m from the north fence on the same line: within FaceFieldReach.
        OpenField(LineEntryMode.Nearest, hard: true, trackE: BandTrackE);
        var first = Cycle(_passLineE, 250, 0);

        Assert.Multiple(() =>
        {
            Assert.That(first.AutoSteerDisengagedThisCycle, Is.True);
            Assert.That(first.DisengageReason, Is.EqualTo(FaceTheField));
        });
    }

    [Test]
    public void A_sliver_of_crop_on_a_line_along_the_headland_does_not_end_it([Values] bool uTurns)
    {
        // The crop reaches into the band across the line for 5 m at 100-105 m north: less than a
        // pass going on into the field, so the line's end is still the fence ahead, not the
        // sliver's edge (the end of a pass is looked at as the tractor leaves the crop).
        var headland = new List<Vec3>
        {
            new(-80, 10, 0), new(80, 10, 0), new(80, 270, 0), new(-80, 270, 0),
            new(-80, 105, 0), new(-95, 105, 0), new(-95, 100, 0), new(-80, 100, 0),
        };
        OpenField(LineEntryMode.Nearest, hard: true, trackE: BandTrackWithoutUTurn(uTurns), headlandLine: headland);
        _pipeline.SetYouTurnEnabled(uTurns);
        var (track, off) = DriveUntilOff(_passLineE, 40, 0, untilN: 289);

        Assert.Multiple(() =>
        {
            Assert.That(track.Any(p => p.Northing > 100 && p.Northing < 105), "the line crosses the sliver");
            Assert.That(off, Is.Not.Null, "AutoSteer went off");
            Assert.That(off!.DisengageReason, Is.EqualTo(GpsPipelineService.HeadlandPassEndReason));
            Assert.That(track[^1].Northing, Is.GreaterThan(290 - YouTurnPathingService.HeadlandPassStopReach - 2),
                "not at the sliver");
        });
    }

    [Test]
    public void A_line_from_the_headland_into_the_crop_is_left_to_the_end_of_the_pass()
    {
        // Joined in the south headland facing north on the ordinary pass: the line runs into the
        // crop, so nothing here stops it before the north headland. Driven on into it, past where
        // the watch of a line along the headland stops, 20 m before the fence (Sourcery on fork
        // #325: driven to 240 m only, a watch armed for this pass, stopping at 270 m, passed).
        OpenField(LineEntryMode.Nearest, hard: true);
        double stopsAt = 290 - YouTurnPathingService.HeadlandPassStopReach;
        var (track, off) = DriveUntilOff(_passLineE, 0, 0, untilN: stopsAt + 15);

        Assert.Multiple(() =>
        {
            Assert.That(off, Is.Null, off?.DisengageReason);
            Assert.That(track[^1].Northing, Is.GreaterThanOrEqualTo(stopsAt + 14));
            Assert.That(track.Max(p => Math.Abs(p.Easting - _passLineE)), Is.LessThan(0.5), "on the line all the way");
        });
    }

    /// <summary><see cref="DriveFrom"/> until AutoSteer goes off: the pivot's track and the cycle
    /// that took it off (null if it stayed on).</summary>
    private (List<Vec3> Track, GpsCycleResult? Off) DriveUntilOff(double e0, double n0, double headingDeg, double untilN)
    {
        double e = e0, n = n0, h = headingDeg * Math.PI / 180.0, step = SpeedKmh / 3.6 * 0.1;
        var track = new List<Vec3>();
        for (int i = 0; i < 3000 && n < untilN && n > -15; i++)
        {
            var r = Cycle(e, n, h);
            track.Add(new Vec3(e, n, h));
            if (r.AutoSteerDisengagedThisCycle) return (track, r);
            double steer = r.Guidance!.SteerAngle * Math.PI / 180.0;
            h += step / Wheelbase * Math.Tan(steer);
            e += Math.Sin(h) * step;
            n += Math.Cos(h) * step;
        }
        return (track, null);
    }

    /// <summary><see cref="Drive"/> from (<paramref name="e0"/>, <paramref name="n0"/>).</summary>
    private List<Vec3> DriveFrom(double e0, double n0, double headingDeg, double untilN)
    {
        double e = e0, n = n0, h = headingDeg * Math.PI / 180.0, step = SpeedKmh / 3.6 * 0.1;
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

    // ---- Steering the tractor for the implement: a recorded path and the contour pass are its lines, as a pass is; a
    // path planned for the tractor is driven with the app's own steering. (The U-turn: ImplementSteerTurnRigTests.)

    private static List<Vec3> North(double e, double fromN, double toN)
    {
        var line = new List<Vec3>();
        for (double n = fromN; n <= toN; n += 2) line.Add(new Vec3(e, n, 0));
        return line;
    }

    [Test]
    public void Steered_for_the_implement_the_way_onto_the_pass_is_driven_with_the_apps_own_steering()
    {
        OpenField(LineEntryMode.PassStart);
        var spy = new ImplementSteerSpy();
        _pipeline.ImplementSteeringForTests = spy;
        var r = Cycle(0, 0, 70 * Math.PI / 180);
        Assert.Multiple(() =>
        {
            Assert.That(r.LineEntryPath, Is.Not.Null, "the way is driven");
            Assert.That(spy.LineCalls, Is.Zero, "not asked for an angle");
            Assert.That(spy.AppCalls, Is.EqualTo(1), "told of the app's");
            Assert.That(r.Guidance!.SteerAngle, Is.EqualTo(spy.LastAppDeg).Within(1e-9), "the angle sent");
        });
    }

    [Test]
    public void Steered_for_the_implement_the_pass_takes_over_once_the_tractor_is_on_the_ways_last_straight()
    {
        OpenField(LineEntryMode.PassStart);
        var spy = new ImplementSteerSpy { Answers = false };
        _pipeline.ImplementSteeringForTests = spy;
        var way = Cycle(0, 0, 70 * Math.PI / 180).LineEntryPath!;
        var end = way[^1];
        double h = Math.Atan2(end.Easting - way[^2].Easting, end.Northing - way[^2].Northing);
        Vec3 At(double back, double right) => new(end.Easting - Math.Sin(h) * back + Math.Cos(h) * right,
            end.Northing - Math.Cos(h) * back - Math.Sin(h) * right, h);

        var beside = At(1.5, 0.8);
        Assert.That(Cycle(beside.Easting, beside.Northing, h).LineEntryPath, Is.Not.Null, "0.8 m beside it, still the way's");
        var on = At(1.5, 0.3);
        var r = Cycle(on.Easting, on.Northing, h);
        Assert.Multiple(() =>
        {
            Assert.That(r.LineEntryPath, Is.Null, "the pass takes over before the way's end");
            Assert.That(spy.LineCalls, Is.EqualTo(1), "asked on the pass");
            Assert.That(r.Guidance!.SteerAngle, Is.EqualTo(spy.LastAppDeg).Within(1e-9), "no answer yet: the pass's own guidance, and told of it");
        });
        spy.Answers = true;
        Assert.That(Cycle(on.Easting, on.Northing, h).Guidance!.SteerAngle, Is.EqualTo(spy.LineDeg).Within(1e-9), "then the implement's");
    }

    [Test]
    public void Steered_for_the_implement_a_recorded_path_is_its_line_and_the_way_to_it_the_apps()
    {
        OpenField(LineEntryMode.Nearest);
        var spy = new ImplementSteerSpy();
        _pipeline.ImplementSteeringForTests = spy;

        // On the route: a line for the working point itself.
        _pipeline.SetRecordedPathGuidance(null, North(30, 20, 200), 0);
        var onRoute = Cycle(30.3, 40, 0);
        Assert.Multiple(() =>
        {
            Assert.That(spy.LineCalls, Is.EqualTo(1));
            Assert.That(spy.LastLine![^1].Easting, Is.EqualTo(30).Within(1e-9), "the route is the implement's line");
            Assert.That(onRoute.Guidance!.SteerAngle, Is.EqualTo(spy.LineDeg).Within(1e-9));
        });

        // On the way to it: planned for the tractor.
        var approach = new List<Vec3> { new(10, 20, 0), new(10, 30, 0), new(20, 40, 0), new(30, 50, 0) };
        _pipeline.SetRecordedPathGuidance(approach, North(30, 50, 200), 0);
        var onWay = Cycle(10.2, 21, 0);
        Assert.Multiple(() =>
        {
            Assert.That(spy.LineCalls, Is.EqualTo(1), "the approach is the tractor's");
            Assert.That(spy.AppCalls, Is.EqualTo(1));
            Assert.That(onWay.Guidance!.SteerAngle, Is.EqualTo(spy.LastAppDeg).Within(1e-9));
        });
    }

    [Test]
    public void Steered_for_the_implement_the_contour_pass_is_its_line()
    {
        OpenField(LineEntryMode.Nearest);
        _pipeline.SetHasActiveField(true);
        _pipeline.LoadContours(new[] { North(36, 20, 200) });
        _pipeline.SetContourMode(true);
        var spy = new ImplementSteerSpy();
        _pipeline.ImplementSteeringForTests = spy;
        GpsCycleResult r = null!;
        for (int i = 0; i < 5; i++) r = Cycle(30, 40 + i * 0.22, 0);
        Assert.Multiple(() =>
        {
            Assert.That(spy.LineCalls, Is.GreaterThan(0), "the contour pass handed over");
            Assert.That(r.Guidance!.SteerAngle, Is.EqualTo(spy.LineDeg).Within(1e-9));
        });
    }

    [Test]
    public void With_Stanley_the_way_onto_the_pass_is_not_steered_for_the_implement()
    {
        _config.Guidance.IsPurePursuit = false;
        OpenField(LineEntryMode.PassStart);
        var spy = new ImplementSteerSpy();
        _pipeline.ImplementSteeringForTests = spy;
        var r = Cycle(0, 0, 70 * Math.PI / 180);
        Assert.Multiple(() =>
        {
            Assert.That(r.LineEntryPath, Is.Not.Null);
            Assert.That(spy.LineCalls, Is.Zero, "Stanley is not steered for the implement");
            Assert.That(r.Guidance!.SteerAngle, Is.Not.EqualTo(spy.LineDeg));
        });
    }
}
