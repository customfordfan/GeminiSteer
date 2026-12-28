// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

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

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using NSubstitute;

using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The way through the headland at a dead end (U-turn settings › Dead end; fork only), through the
/// real GPS cycle. The field is 100 × 200 m with a hard fence. The tractor works north on the pass at
/// the crop's east edge (pass 0, its implement E 63-66) beside a strip of trees (a hard U-turn
/// obstacle, E 20-61, N 100-195): no U-turn onto the pass west of it fits before the trees, and the
/// north headland (12 m) is closed west of the pass. The headland east of the crop is 34 m wide, the
/// south one 30 m: the way goes on out of the crop, round by the east and south headlands, and into
/// pass -1 at its south end, going north.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class HeadlandWayPipelineTests
{
    private const double Wheelbase = 2.5;
    private const double SpeedKmh = 8;
    private const double TrackE = 63;
    private const double CropEnd = 188;

    private readonly Wgs84 _origin = new(43.7128, -74.006);
    private LocalPlane _plane = null!;
    private PipelineIntents _intents = null!;
    private IAudioService _audio = null!;
    private GpsService _gpsService = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;
    private ConfigurationStore _config = null!;
    private CoverageMapService _coverage = null!;
    private Boundary _boundary = null!;
    private readonly List<string> _log = new();

    private sealed class ListLogger<T>(List<string> into) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= (Environment.GetEnvironmentVariable("HW_DEBUG") == "1" ? LogLevel.Debug : LogLevel.Information);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lock (into) into.Add(formatter(state, exception));
        }
    }

    [SetUp]
    public void SetUp()
    {
        _log.Clear();
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _config = ConfigurationStore.Instance;
        _config.Vehicle.AntennaPivot = 0;
        _config.Vehicle.AntennaOffset = 0;
        _config.Vehicle.AntennaHeight = 0;
        _config.Vehicle.Wheelbase = Wheelbase;
        _config.Tool.SetToolType("rear");
        _config.Tool.Width = 3;
        _config.NumSections = 1;
        _config.Tool.SetSectionWidth(0, 300);
        _config.Tool.Overlap = 0;
        _config.Guidance.UTurnRadius = 6;
        _config.Guidance.UTurnDistanceFromBoundary = 1;

        _gpsService = new GpsService();
        _gpsService.Start();
        var toolPosition = new ToolPositionService(_config);
        var coverage = _coverage = new CoverageMapService(_config);
        var sectionControl = new SectionControlService(toolPosition, coverage, _config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gpsService, _config);
        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));
        _intents = new PipelineIntents();
        _audio = Substitute.For<IAudioService>();
        _pipeline = new GpsPipelineService(
            _gpsService, toolPosition, new TrackGuidanceService(),
            sectionControl, coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    new Geometry.PolygonOffsetService(), _config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, _config),
                new ListLogger<YouTurnStateMachine>(_log), _config),
            _audio,
            _intents,
            headingFusion,
            new ListLogger<GpsPipelineService>(_log),
            _config,
            new PositionEstimator());

        _plane = new LocalPlane(_origin, new SharedFieldProperties());
        _pipeline.SetLocalPlane(_plane);
        _pipeline.SynchronousMode = true;
        _pipeline.HeadlandWayInline = true;
        _pipeline.Start();
        _results = new List<GpsCycleResult>();
        _pipeline.CycleCompleted += r => _results.Add(r);
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.Stop();
        _gpsService.Stop();
        TestContext.Out.WriteLine(string.Join("\n", _log.Where(l => l.Contains("[HeadlandWay]")).Take(40)));
        if (Environment.GetEnvironmentVariable("HW_DEBUG") == "1")
            TestContext.Out.WriteLine(string.Join("\n", _log.Where(l => !l.Contains("[Guidance]")).Take(150)));
    }

    private void OpenField(DeadEndWayMode mode, double eastFence = 100, List<Vec3>? headland = null, bool trees = true,
        List<BoundaryPoint>? fence = null)
    {
        _config.Guidance.DeadEndWay = mode;
        var outer = new BoundaryPolygon
        {
            Points = fence ?? new List<BoundaryPoint> { new(0, 0, 0), new(eastFence, 0, 0), new(eastFence, 200, 0), new(0, 200, 0) },
            IsHard = true,
        };
        bool withTrees = trees;
        var treeStrip = new BoundaryPolygon
        {
            Points = new List<BoundaryPoint> { new(20, 100, 0), new(61, 100, 0), new(61, 195, 0), new(20, 195, 0) },
            IsHard = true,
            AtObstacle = ObstacleAction.Turn,
        };
        _boundary = new Boundary { OuterBoundary = outer };
        if (withTrees) _boundary.InnerBoundaries.Add(treeStrip);
        _pipeline.SetBoundary(_boundary);
        _pipeline.SetHeadlandLine(headland ?? new List<Vec3>
        {
            new(10, 30, 0), new(66, 30, 0), new(66, CropEnd, 0), new(10, CropEnd, 0),
        });
        var track = Models.Track.Track.FromABLine("AB", new Vec3(TrackE, 0, 0), new Vec3(TrackE, 200, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetYouTurnEnabled(true);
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

    private static bool IsDeadEndOffer(GpsCycleResult r) =>
        r.LineEntryOfferPass is { } offer && offer.StartsWith(GpsPipelineService.DeadEndOfferPrefix, StringComparison.Ordinal);

    /// <summary>On pass -1 (E 61.5), going north, 15 m into the crop: the way has been driven.</summary>
    private static bool OnPassWestInCrop(Vec3 p, GpsCycleResult r) =>
        r.Guidance?.HowManyPathsAway == -1 && Math.Cos(p.Heading) > 0.99 && Math.Abs(p.Easting - (TrackE - 1.5)) < 0.3 && p.Northing > 45;

    /// <summary>Drive a bicycle on the cycle's steer angle from the pass at N 115, going north, for up
    /// to 3000 cycles, until AutoSteer goes off or the tractor is on pass -1 in the crop. An offer of
    /// the way is answered with <paramref name="answer"/> when it shows; <paramref name="each"/> is
    /// called after each cycle.</summary>
    private List<(Vec3 Pose, GpsCycleResult Result)> Drive(bool? answer = null, Action<GpsCycleResult>? each = null,
        Func<Vec3, GpsCycleResult, bool>? done = null)
    {
        done ??= OnPassWestInCrop;
        double e = TrackE + 1.5, n = 115, h = 0, step = SpeedKmh / 3.6 * 0.1;
        var run = new List<(Vec3, GpsCycleResult)>();
        bool answered = false;
        for (int i = 0; i < 3000; i++)
        {
            var r = Cycle(e, n, h);
            var pose = new Vec3(e, n, h);
            run.Add((pose, r));
            each?.Invoke(r);
            if (!r.IsAutoSteerEngaged || r.Guidance is not { } g || done(pose, r)) break;
            if (!answered && answer is { } take && IsDeadEndOffer(r))
            {
                answered = true;
                _intents.RequestLineEntryAnswer(take);
            }
            double steer = g.SteerAngle * Math.PI / 180.0;
            h += step / Wheelbase * Math.Tan(steer);
            e += Math.Sin(h) * step;
            n += Math.Cos(h) * step;
        }
        return run;
    }

    /// <summary>The way driven: the pivot stays 1 m inside the fence and, from where it leaves the
    /// crop at the end of its pass until it is on pass -1 going north, out of the crop.</summary>
    private static void AssertDrivenThroughTheHeadland(List<(Vec3 Pose, GpsCycleResult Result)> run)
    {
        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass -1 in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1} " +
            $"(pass {last.Result.Guidance?.HowManyPathsAway}, AutoSteer {last.Result.IsAutoSteerEngaged}: {last.Result.DisengageReason})");
        Assert.That(last.Result.IsAutoSteerEngaged, Is.True);
        bool left = false;
        foreach (var (p, r) in run)
        {
            Assert.That(p.Easting, Is.InRange(1.0, 99.0), $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
            Assert.That(p.Northing, Is.InRange(1.0, 199.0), $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
            if (p.Northing > CropEnd + 0.5) left = true;
            if (!left || (r.Guidance?.HowManyPathsAway == -1 && Math.Cos(p.Heading) > 0.98 && p.Northing < 60)) continue;
            bool inCrop = p.Easting > 10 && p.Easting < 66 && p.Northing > 30 && p.Northing < CropEnd;
            Assert.That(inCrop, Is.False, $"out of the crop on the way, not at {p.Easting:F1},{p.Northing:F1}");
        }
        Assert.That(left, Is.True, "the way goes on past the crop's end");
    }

    /// <summary>AutoSteer went off at the end of the pass, as with no way: just past the crop's end.</summary>
    private static void AssertStoppedAtTheEndOfThePass(List<(Vec3 Pose, GpsCycleResult Result)> run)
    {
        var last = run[^1];
        Assert.That(last.Result.IsAutoSteerEngaged, Is.False, "AutoSteer goes off at the end of the pass");
        Assert.That(last.Result.DisengageReason, Does.Contain("end of the pass"));
        Assert.That(last.Pose.Northing, Is.InRange(CropEnd, CropEnd + 4), "just past the crop's end");
        Assert.That(last.Pose.Easting, Is.EqualTo(TrackE + 1.5).Within(0.3), "still on its pass");
    }

    [Test]
    public void Where_the_pass_leaves_the_crop_at_a_slant_the_way_starts_clear_of_it()
    {
        // The crop's north-east corner cut at 18 degrees to the passes: half a metre past the crop's end
        // the pivot is still within the crop's room and the implement's west corner 4.5 m in the crop, and
        // the search stopped at its first pose (every dead end of the farm job harness on Tapada da
        // Casa, 1 Dec 2026). It starts on along the pass where the rig is clear of the crop.
        OpenField(DeadEndWayMode.Drive, headland: new List<Vec3>
        {
            new(10, 30, 0), new(66, 30, 0), new(66, 170, 0), new(60, 188, 0), new(10, 188, 0),
        });
        var run = Drive();

        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass -1 in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1} " +
            $"(AutoSteer {last.Result.IsAutoSteerEngaged}: {last.Result.DisengageReason})");
        Assert.That(last.Result.IsAutoSteerEngaged, Is.True);
        Assert.That(_log, Has.Some.Contains("m on along the pass, clear of the crop"));
        foreach (var (p, _) in run)
        {
            Assert.That(p.Easting, Is.InRange(1.0, 99.0), $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
            Assert.That(p.Northing, Is.InRange(1.0, 199.0), $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
        }
    }

    [Test]
    public void Asked_the_way_is_offered_and_taken_it_is_driven_to_a_pass_still_to_do()
    {
        OpenField(DeadEndWayMode.Ask);
        var run = Drive(answer: true);

        var offered = run.Select(x => x.Result).FirstOrDefault(IsDeadEndOffer);
        Assert.That(offered, Is.Not.Null, "the way is offered");
        Assert.That(offered!.LineEntryOfferPass, Is.EqualTo(GpsPipelineService.DeadEndOfferPrefix + "1L"));
        Assert.That(offered.LineEntryPath, Is.Not.Null.And.Count.GreaterThan(10), "drawn");
        Assert.That(offered.LineEntryPath![0].Northing, Is.EqualTo(CropEnd).Within(1.0), "drawn from the crop's end");
        _audio.Received(1).Play(SoundEffect.YouTurnApproach);
        AssertDrivenThroughTheHeadland(run);
        Assert.That(_log, Has.Some.Contains("[HeadlandWay] The operator took the way to pass 1L"));
    }

    [Test]
    public void Asked_and_not_answered_AutoSteer_goes_off_at_the_end_of_the_pass()
    {
        OpenField(DeadEndWayMode.Ask);
        var run = Drive();

        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.True, "offered");
        AssertStoppedAtTheEndOfThePass(run);
        Assert.That(_log, Has.Some.Contains("was not answered by the end of the pass"));
    }

    [Test]
    public void Asked_and_refused_AutoSteer_goes_off_at_the_end_of_the_pass()
    {
        OpenField(DeadEndWayMode.Ask);
        var run = Drive(answer: false);

        AssertStoppedAtTheEndOfThePass(run);
        Assert.That(run.SkipWhile(x => !IsDeadEndOffer(x.Result)).Skip(2).Any(x => IsDeadEndOffer(x.Result)), Is.False,
            "the offer is gone once refused");
    }

    [Test]
    public void Without_asking_the_way_is_driven_and_the_operator_is_told()
    {
        OpenField(DeadEndWayMode.Drive);
        var run = Drive();

        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False, "nothing offered");
        Assert.That(run.Select(x => x.Result.PassNotice).Where(t => t != null),
            Has.Some.Contains("AutoSteer drives through the headland to pass 1L"));
        AssertDrivenThroughTheHeadland(run);
    }

    [Test]
    public void Switched_off_the_end_of_the_pass_is_as_before()
    {
        OpenField(DeadEndWayMode.Off);
        var run = Drive(answer: true);

        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False);
        Assert.That(_log, Has.None.Contains("[HeadlandWay]"));
        AssertStoppedAtTheEndOfThePass(run);
    }

    [TestCase(DeadEndWayMode.Ask)]
    [TestCase(DeadEndWayMode.Drive)]
    public void Switched_off_on_the_Fork_Extras_page_the_end_of_the_pass_is_as_official(DeadEndWayMode mode)
    {
        // Fork Extras › The U-turn tab's extras off: the operator's choice is kept and not used.
        _config.ForkExtras.Off = ForkExtra.UTurnExtras;
        OpenField(mode);
        var run = Drive(answer: true);

        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False);
        Assert.That(_log, Has.None.Contains("[HeadlandWay]"));
        Assert.That(_config.Guidance.DeadEndWay, Is.EqualTo(mode), "the choice is kept");
        AssertStoppedAtTheEndOfThePass(run);
    }

    [Test]
    public void With_no_way_through_the_operator_is_told_and_AutoSteer_goes_off_at_the_end()
    {
        // The headland east of the crop is 6 m wide: no way round.
        OpenField(DeadEndWayMode.Ask, eastFence: 72);
        var run = Drive(answer: true);

        Assert.That(run.Select(x => x.Result.LineEntryNotice), Has.Some.EqualTo(HeadlandWayStep.NoWayNotice));
        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False);
        AssertStoppedAtTheEndOfThePass(run);
    }

    [Test]
    public void An_obstacle_changed_under_the_way_takes_AutoSteer_off()
    {
        OpenField(DeadEndWayMode.Drive);
        bool changed = false;
        var run = Drive(each: r =>
        {
            if (changed || r.Guidance?.HowManyPathsAway != -1) return;
            changed = true; // off the tractor's pass: a tree added in the east headland
            var tree = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(80, 60, 0), new(84, 60, 0), new(84, 64, 0), new(80, 64, 0) },
                IsHard = true,
                AtObstacle = ObstacleAction.Turn,
            };
            var moved = new Boundary { OuterBoundary = _boundary.OuterBoundary };
            moved.InnerBoundaries.AddRange(_boundary.InnerBoundaries);
            moved.InnerBoundaries.Add(tree);
            _pipeline.SetBoundary(moved);
        });

        Assert.That(changed, Is.True);
        var last = run[^1];
        Assert.That(last.Result.IsAutoSteerEngaged, Is.False);
        Assert.That(last.Result.DisengageReason, Is.EqualTo(HeadlandWayStep.ObstaclesChangedReason));
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [TestCase("headland")]
    [TestCase("radius")]
    public void The_headland_or_a_setting_changed_under_the_way_takes_AutoSteer_off(string what)
    {
        // Sourcery on fork #412: only the obstacles were looked at while the way is driven, so a way
        // found for another headland or other settings was driven on.
        OpenField(DeadEndWayMode.Drive);
        bool changed = false;
        var run = Drive(each: r =>
        {
            if (changed || r.Guidance?.HowManyPathsAway != -1) return;
            changed = true; // off the tractor's pass
            if (what == "headland")
                _pipeline.SetHeadlandLine(new List<Vec3>
                {
                    new(10, 30, 0), new(70, 30, 0), new(70, CropEnd, 0), new(10, CropEnd, 0),
                });
            else
                _config.Guidance.UTurnRadius += 1;
        });

        Assert.That(changed, Is.True);
        var last = run[^1];
        Assert.That(last.Result.IsAutoSteerEngaged, Is.False);
        Assert.That(last.Result.DisengageReason, Is.EqualTo(HeadlandWayStep.FieldChangedReason));
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void In_the_background_the_cycle_does_not_wait_for_the_search()
    {
        // As in the scenario harnesses' synchronous cycles and the simulator's time-lapse: the search
        // held the cycle for up to 3 s there, and "GPS data lost" took AutoSteer off (1 Dec 2026).
        _pipeline.HeadlandWayInline = false;
        OpenField(DeadEndWayMode.Drive);
        int cycle = 0, lookedAt = -1, foundAt = -1;
        var run = Drive(each: _ =>
        {
            cycle++;
            if (lookedAt < 0 && _log.Any(l => l.Contains("looking for a way through the headland")))
            {
                lookedAt = cycle;
                // Real time goes on while the tractor drives: give the search its time, as a cycle a
                // tenth of a second later would.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 5000 && _pipeline.HeadlandWaySearching) Thread.Sleep(5);
            }
            if (foundAt < 0 && _log.Any(l => l.Contains("[HeadlandWay] Way through the headland"))) foundAt = cycle;
        });

        Assert.That(lookedAt, Is.GreaterThan(0), "looked for");
        Assert.That(foundAt, Is.GreaterThan(lookedAt), "found in a later cycle than the one that started the search");
        AssertDrivenThroughTheHeadland(run);
    }

    [Test]
    public void A_dead_end_with_no_way_is_not_searched_again_when_AutoSteer_comes_back_on()
    {
        OpenField(DeadEndWayMode.Ask, eastFence: 72);
        double step = SpeedKmh / 3.6 * 0.1;
        bool toggled = false;
        var notices = new List<string?>();
        for (double n = 115; n < CropEnd - 2; n += step)
        {
            var r = Cycle(TrackE + 1.5, n, 0);
            notices.Add(r.LineEntryNotice);
            if (!toggled && _log.Any(l => l.Contains("No way through the headland from pass")))
            {
                toggled = true; // the operator switches AutoSteer off and on again, where he is
                _pipeline.SetAutoSteerEngaged(false);
                notices.Add(Cycle(TrackE + 1.5, n + step / 2, 0).LineEntryNotice);
                _pipeline.SetAutoSteerEngaged(true);
            }
        }

        Assert.That(toggled, Is.True, "no way found");
        Assert.That(_log.Count(l => l.Contains("looking for a way through the headland")), Is.EqualTo(1), "looked for once");
        Assert.That(notices.Count(t => t == HeadlandWayStep.NoWayNotice), Is.EqualTo(1), "told once");
    }

    // ── Phase 2: over passes already worked ─────────────────────────────

    /// <summary>The crop runs on east of the tractor's pass to E 94: the headland east of it is 6 m wide,
    /// and the headland alone has no way round to pass 1L (as
    /// <see cref="With_no_way_through_the_operator_is_told_and_AutoSteer_goes_off_at_the_end"/>). The
    /// passes east of the tractor's, E 66-94, are worked (the coverage map painted them over the crop):
    /// the way may go down them to the south headland. Renato's idea at Tapada da Casa's 3R south,
    /// 14 Nov 2026: "it could be 2R", a worked pass.</summary>
    private void OpenFieldWithPassesWorkedEast(DeadEndWayMode mode, bool painted = true)
    {
        // The east fence 2 m past the crop: no room for the rig there, so the headland alone is no way.
        OpenField(mode, eastFence: 96,
            headland: new List<Vec3> { new(10, 30, 0), new(94, 30, 0), new(94, CropEnd, 0), new(10, CropEnd, 0) });
        _coverage.SetFieldBounds(0, 96, 0, 200);
        if (!painted) return;
        // Pass by pass, north, 3 m wide, over the crop: as the drill painted them.
        for (double e0 = 66; e0 < 94 - 1e-9; e0 += 3)
        {
            double e1 = Math.Min(94, e0 + 3);
            _coverage.StartMapping(0, new Vec2(e0, 30), new Vec2(e1, 30));
            for (double n = 31; n <= CropEnd; n += 1)
                _coverage.AddCoveragePoint(0, new Vec2(e0, n), new Vec2(e1, n));
            _coverage.StopMapping(0);
        }
        Assert.That(_coverage.IsPointCovered(80.2, 100.3), Is.True, "painted");
    }

    [Test]
    public void With_no_way_in_the_headland_the_way_goes_over_passes_already_worked()
    {
        OpenFieldWithPassesWorkedEast(DeadEndWayMode.Drive);
        var run = Drive();

        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass 1L in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1} " +
            $"(pass {last.Result.Guidance?.HowManyPathsAway}, AutoSteer {last.Result.IsAutoSteerEngaged}: {last.Result.DisengageReason})");
        Assert.That(_log, Has.Some.Contains("[HeadlandWay] Way through the headland and over passes already worked"));
        Assert.That(run.Select(x => x.Result.PassNotice).Where(t => t != null),
            Has.Some.Contains("AutoSteer drives through the headland and over passes already worked to pass 1L"));

        // From the crop's end until it is on 1L: the tractor's middle and its rear wheels never on the
        // crop still to do (west of E 66 in the crop: the tractor's own pass and those west of it), and
        // over the worked passes somewhere.
        bool left = false, overWorked = false;
        foreach (var (p, r) in run)
        {
            Assert.That(p.Easting, Is.InRange(1.0, 99.0), $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
            Assert.That(p.Northing, Is.InRange(1.0, 199.0), $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
            if (p.Northing > CropEnd + 0.5) left = true;
            if (!left || (r.Guidance?.HowManyPathsAway == -1 && Math.Cos(p.Heading) > 0.98 && p.Northing < 60)) continue;
            if (p.Northing >= CropEnd || p.Northing <= 30 || p.Easting >= 94 || p.Easting <= 10) continue;
            double ae = Math.Cos(p.Heading), an = -Math.Sin(p.Heading);
            foreach (double side in new[] { -1.0, 0.0, 1.0 }) // the rear wheels, 1 m either side
                Assert.That(p.Easting + side * ae, Is.GreaterThan(66.0),
                    $"on the crop still to do at {p.Easting + side * ae:F1},{p.Northing + side * an:F1}");
            overWorked = true;
        }
        Assert.That(left, Is.True, "the way goes on past the crop's end");
        Assert.That(overWorked, Is.True, "over the passes already worked");
    }

    [Test]
    public void Asked_the_way_over_passes_already_worked_says_so()
    {
        OpenFieldWithPassesWorkedEast(DeadEndWayMode.Ask);
        var run = Drive(answer: true);

        var offered = run.Select(x => x.Result).FirstOrDefault(IsDeadEndOffer);
        Assert.That(offered, Is.Not.Null, "the way is offered");
        Assert.That(offered!.LineEntryOfferPass,
            Is.EqualTo(GpsPipelineService.DeadEndOfferPrefix + "1L" + GpsPipelineService.DeadEndOverWorked));
        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass 1L in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1}");
    }

    [Test]
    public void With_nothing_worked_there_is_no_way_as_before()
    {
        // The same field with nothing painted: the way may not cross the crop still to do.
        OpenFieldWithPassesWorkedEast(DeadEndWayMode.Ask, painted: false);
        var run = Drive(answer: true);

        Assert.That(run.Select(x => x.Result.LineEntryNotice), Has.Some.EqualTo(HeadlandWayStep.NoWayNotice));
        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False);
        Assert.That(_log, Has.None.Contains("over passes already worked"));
        AssertStoppedAtTheEndOfThePass(run);
    }

    // ── Phase 2b: back along a pass already worked ──────────────────────────────────────────────

    /// <summary>The tractor's own pass is worked (painted) and is the only way to the other end: the crop
    /// ends at its east edge (E 66) with the fence 1.5 m beyond, and pass 1L west of it is still to do, so
    /// the implement, exactly as wide as the pass, cannot keep off the crop still to do going back down it
    /// by the search's way (phase 2). Above the north end the fence makes room (a bay, E 55-100 and N 188-230)
    /// to turn round onto the pass itself, going south; at its south end the fence makes room again
    /// (E 67.5-100, N 0-25) for the U-turn onto 1L, a loop out east first. Renato's idea at Casa, 14 Nov
    /// 2026: "podia ser 2R", back along a pass done.</summary>
    private void OpenFieldBackAlongThePassDone(DeadEndWayMode mode, bool painted = true, double paintedFrom = 31,
        double fenceBesidePass = 67.5)
    {
        OpenField(mode,
            fence: new List<BoundaryPoint>
            {
                new(0, 0, 0), new(100, 0, 0), new(100, 25, 0), new(fenceBesidePass, 25, 0), new(fenceBesidePass, 188, 0), new(100, 188, 0),
                new(100, 230, 0), new(55, 230, 0), new(55, 200, 0), new(0, 200, 0),
            },
            headland: new List<Vec3> { new(10, 30, 0), new(66, 30, 0), new(66, CropEnd, 0), new(10, CropEnd, 0) });
        _coverage.SetFieldBounds(0, 100, 0, 230);
        if (!painted) return;
        // Pass 1R (pass 0), E 63-66, north, over the crop: as the drill painted it on the way up.
        _coverage.StartMapping(0, new Vec2(63, paintedFrom - 1), new Vec2(66, paintedFrom - 1));
        for (double n = paintedFrom; n <= CropEnd; n += 1)
            _coverage.AddCoveragePoint(0, new Vec2(63, n), new Vec2(66, n));
        _coverage.StopMapping(0);
        Assert.That(_coverage.IsPointCovered(64.6, 150.3), Is.True, "painted");
    }

    [Test]
    public void With_no_way_to_a_pass_still_to_do_the_way_goes_back_along_the_pass_done_and_turns_at_its_far_end()
    {
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Drive);
        var run = Drive();

        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass 1L in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1} " +
            $"(pass {last.Result.Guidance?.HowManyPathsAway}, AutoSteer {last.Result.IsAutoSteerEngaged}: {last.Result.DisengageReason})");
        Assert.That(last.Result.IsAutoSteerEngaged, Is.True);
        Assert.That(_log, Has.Some.Contains("[HeadlandWay] Way through the headland from pass 1R to pass 1R, already worked, back along it to turn onto pass 1L at its far end"));
        Assert.That(_log, Has.Some.Contains("[YouTurn] Driving back along pass 0, already worked: the U-turn at its far end goes onto pass -1"));
        Assert.That(run.Select(x => x.Result.PassNotice).Where(t => t != null),
            Has.Some.Contains("AutoSteer drives through the headland and back along pass 1R, already worked, to turn onto pass 1L at its far end"));

        // Round in the bay, back down its own pass going south, on its line, then the U-turn at the
        // south end onto 1L: never on the crop still to do (1L, E 60-63) before that turn, the implement
        // too (3 m, rear-fixed: E 63-66 on its pass), and the implement inside the fence (E 67.5 there).
        // The implement is allowed 0.5 m over the crop as driven: coming onto the pass the steering is
        // up to 0.3 m off it, and the implement's corner went 0.38 m over the corner of 1L's crop, 0.2 m
        // before its end (the way as planned keeps it off within 0.1 m, HeadlandWayFits).
        bool inBay = false, backDown = false, turned = false;
        var implement = new ToolPositionService(_config); // rear-fixed: placed by the pose alone
        foreach (var (p, r) in run)
        {
            implement.Update(p, p.Heading);
            var tool = implement.ToolPosition;
            var ends = new[] { -1.5, 1.5 }.Select(x => new Vec2(tool.Easting + Math.Cos(tool.Heading) * x,
                tool.Northing - Math.Sin(tool.Heading) * x)).ToArray();
            Assert.That(GeometryMath.IsPointInPolygon(_boundary.OuterBoundary!.Points.Select(q => new Vec3(q.Easting, q.Northing, 0)).ToList(),
                p.Easting, p.Northing), Is.True, $"inside the fence at {p.Easting:F1},{p.Northing:F1}");
            if (p.Northing > CropEnd + 6) inBay = true;
            if (inBay && Math.Cos(p.Heading) < -0.99 && p.Northing < 150 && p.Northing > 40)
            {
                backDown = true;
                Assert.That(p.Easting, Is.EqualTo(TrackE + 1.5).Within(0.3), $"on its pass going back south at {p.Northing:F1}");
                Assert.That(r.Guidance?.HowManyPathsAway, Is.EqualTo(0));
            }
            if (backDown && p.Northing < 30) turned = true;
            if (!turned && inBay && p.Northing < CropEnd && p.Northing > 30)
                Assert.That(p.Easting, Is.GreaterThan(63.5), $"off the crop still to do at {p.Easting:F1},{p.Northing:F1}");
            foreach (var end in ends)
            {
                if (!turned && inBay && end.Northing < CropEnd - 0.2 && end.Northing > 30)
                    Assert.That(end.Easting, Is.GreaterThan(62.5),
                        $"the implement off the crop still to do, its end at {end.Easting:F2},{end.Northing:F2} with the tractor at {p.Easting:F1},{p.Northing:F1}");
                if (end.Northing > 25 && end.Northing < 188)
                    Assert.That(end.Easting, Is.LessThan(67.5),
                        $"the implement inside the fence, its end at {end.Easting:F2},{end.Northing:F2} with the tractor at {p.Easting:F1},{p.Northing:F1}");
            }
        }
        Assert.That(inBay, Is.True, "round in the bay above the end of the pass");
        Assert.That(backDown, Is.True, "back down its own pass");
        Assert.That(turned, Is.True, "the U-turn at the south end");
    }

    /// <summary>Asked, the way is taken 70 m before the end of the pass (the offer shows at once): the way
    /// runs north along the pass and comes back down over it. Left whole, the follower took the pass
    /// before the way for the tractor coming back and steered straight on, 4 m off the pass and across
    /// the fence; it is cut behind the tractor as it is driven (<see cref="HeadlandWayStep"/>).</summary>
    [Test]
    public void Asked_the_way_back_along_the_pass_done_names_both_passes()
    {
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Ask);
        var run = Drive(answer: true);
        foreach (var (p, r) in run)
            if (Math.Cos(p.Heading) < 0 && r.LineEntryPath is { Count: > 0 } way)
                Assert.That(GeometryMath.Distance(way[0], p), Is.LessThan(14.0),
                    $"the way cut behind the tractor at {p.Easting:F1},{p.Northing:F1}");

        var offered = run.Select(x => x.Result).FirstOrDefault(IsDeadEndOffer);
        Assert.That(offered, Is.Not.Null, "the way is offered");
        Assert.That(offered!.LineEntryOfferPass,
            Is.EqualTo(GpsPipelineService.DeadEndOfferPrefix + "1R" + GpsPipelineService.DeadEndBackAlong + "1L"));
        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass 1L in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1} " +
            $"(pass {last.Result.Guidance?.HowManyPathsAway}, AutoSteer {last.Result.IsAutoSteerEngaged}: {last.Result.DisengageReason})");
    }

    [Test]
    public void With_the_pass_not_painted_there_is_no_way_back_along_it()
    {
        // The same field with nothing painted: the tractor's pass is still to do, so there is no pass done to
        // drive back along, and no way.
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Ask, painted: false);
        var run = Drive(answer: true);

        Assert.That(run.Select(x => x.Result.LineEntryNotice), Has.Some.EqualTo(HeadlandWayStep.NoWayNotice));
        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False);
        Assert.That(_log, Has.None.Contains("back along"));
    }
    /// <summary>A pass along the fence: its implement 1 m from it, the U-turn distance 1 m (the search keeps
    /// 0.3 m more for its grid). The way back
    /// along it keeps no less than the implement has on it, as it was worked (Sourcery on fork #463): held
    /// to the whole distance, the pass itself was too near and there was no way.</summary>
    [Test]
    public void A_pass_done_nearer_the_fence_than_the_U_turn_distance_is_driven_back_along()
    {
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Drive, fenceBesidePass: 67.0);
        var run = Drive();

        var last = run[^1];
        Assert.That(OnPassWestInCrop(last.Pose, last.Result), Is.True,
            $"on pass 1L in the crop at the end, not at {last.Pose.Easting:F1},{last.Pose.Northing:F1} " +
            $"(pass {last.Result.Guidance?.HowManyPathsAway}, AutoSteer {last.Result.IsAutoSteerEngaged}: {last.Result.DisengageReason})");
        Assert.That(_log, Has.Some.Contains("[YouTurn] Driving back along pass 0, already worked"));
        // On the pass the implement keeps what it has there (1 m, its end at E 66) less the slack the check again
        // allows for the search's grid (0.35 m) and the steering's (0.1 m), not just inside the fence (Sourcery on
        // fork #511).
        var implement = new ToolPositionService(_config);
        double nearest = double.PositiveInfinity;
        foreach (var (p, _) in run)
        {
            implement.Update(p, p.Heading);
            var tool = implement.ToolPosition;
            foreach (double x in new[] { -1.5, 1.5 })
            {
                double e = tool.Easting + Math.Cos(tool.Heading) * x, n = tool.Northing - Math.Sin(tool.Heading) * x;
                if (n > 25 && n < 188)
                {
                    nearest = Math.Min(nearest, 67.0 - e);
                    Assert.That(67.0 - e, Is.GreaterThanOrEqualTo(1.0 - 0.35 - 0.1),
                        $"the implement its clearance on the pass, its end at {e:F2},{n:F2} with the tractor at {p.Easting:F1},{p.Northing:F1}");
                }
            }
        }
        TestContext.Out.WriteLine($"the implement nearest the fence beside the pass: {nearest:F2} m");
    }

    /// <summary>The pass done is driven back along only when it is worked nearly all the way (Sourcery on
    /// fork #463): painted only from N 100 to its end, half of it is crop still to do on the way back.</summary>
    [Test]
    public void A_pass_done_only_at_this_end_is_not_driven_back_along()
    {
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Ask, paintedFrom: 100);
        var run = Drive(answer: true);

        Assert.That(run.Select(x => x.Result.LineEntryNotice), Has.Some.EqualTo(HeadlandWayStep.NoWayNotice));
        Assert.That(run.Any(x => IsDeadEndOffer(x.Result)), Is.False);
        Assert.That(_log, Has.None.Contains("back along"));
    }

    /// <summary>The pass the way chose to turn onto at the far end, worked meanwhile (by hand, from another
    /// screen), is not turned onto: it is asked again of the job's map before the turn is built (Sourcery
    /// on fork #463), and the skip mode's turn is looked for.</summary>
    [Test]
    public void The_pass_to_turn_onto_worked_meanwhile_is_not_turned_onto()
    {
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Drive);
        bool paintedThen = false;
        var run = Drive(each: r =>
        {
            if (paintedThen || r.PassNotice?.Contains("back along pass 1R", StringComparison.Ordinal) != true) return;
            paintedThen = true;
            _coverage.StartMapping(0, new Vec2(60, 30), new Vec2(63, 30));
            for (double n = 31; n <= CropEnd; n += 1)
                _coverage.AddCoveragePoint(0, new Vec2(60, n), new Vec2(63, n));
            _coverage.StopMapping(0);
        }, done: (p, r) => p.Northing < 20);

        Assert.That(paintedThen, Is.True, "the way back along was taken");
        int told = _log.FindIndex(l => l.Contains("[YouTurn] Pass -1 is no longer to do at the far end of pass 0, driven back along"));
        Assert.That(told, Is.GreaterThanOrEqualTo(0), "the pass is asked again before the turn is built");
        // No turn onto it (Sourcery on fork #511): the skip mode's turn is looked for at that end instead (the normal
        // mode's, onto 1R's other side, has no room by the fence), and with none the way through the headland, which
        // leaves 1L out as worked; the tractor is never on 1L.
        Assert.That(_log.Skip(told + 1), Has.Some.StartsWith("[HeadlandWay] No U-turn at the end of pass 1R: looking for a way through the headland to 2L"),
            "the skip mode's turn looked for and none made, then the way through the headland, to passes still to do");
        Assert.That(run.Any(x => x.Result.Guidance?.HowManyPathsAway == -1), Is.False, "never on pass 1L");
        Assert.That(_log, Has.None.Contains("Onto the planned path -1"));
    }

    /// <summary>A way back along pass 0 done by hand for the check again (<see cref="YouTurnCreationService.HeadlandWayFits"/>):
    /// from pass 1L's line, north into the bay, east to <paramref name="apexE"/> beside its east fence (E 100) and back
    /// west, then south onto pass 0 and down it. The pass done runs 0.8 m from the fence beside it (E 66.8): on it the
    /// way keeps that, less the grid's slack. The tree strip is left out.</summary>
    private (HeadlandWayFound Way, Boundary Field) WayBackAlongByHand(double apexE)
    {
        OpenFieldBackAlongThePassDone(DeadEndWayMode.Drive, fenceBesidePass: 66.8);
        var path = new List<Vec3>();
        void Leg(double e1, double n1)
        {
            var from = path.Count > 0 ? path[^1] : new Vec3(e1, n1, 0);
            double de = e1 - from.Easting, dn = n1 - from.Northing;
            double h = Math.Atan2(de, dn);
            if (h < 0) h += 2 * Math.PI;
            int k = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(de * de + dn * dn) / 0.25));
            for (int i = path.Count > 0 ? 1 : 0; i <= k; i++)
                path.Add(new Vec3(from.Easting + de * i / k, from.Northing + dn * i / k, h));
        }
        path.Add(new Vec3(61.5, 180, 0));
        Leg(61.5, 192);
        int prefix = path.Count;
        Leg(61.5, 200);
        Leg(apexE, 212);
        Leg(64.5, 224);
        Leg(64.5, 194);
        int onPass = path.Count - 1;
        Leg(64.5, 170);
        var backLine = new List<Vec2>();
        for (double n = CropEnd; n >= 30; n -= 1) backLine.Add(new Vec2(64.5, n));
        var way = new HeadlandWayFound(path, prefix, onPass, Pass: 0, SameWay: false, Length: 120, ExitToStart: 0, Why: "by hand",
            Milliseconds: 0, Then: -1, BackLine: backLine);
        return (way, new Boundary { OuterBoundary = _boundary.OuterBoundary });
    }

    private static readonly List<Vec3> _headland = new() { new(10, 30, 0), new(66, 30, 0), new(66, CropEnd, 0), new(10, CropEnd, 0) };

    private YouTurnCreationService Creation() =>
        new(NullLogger<YouTurnCreationService>.Instance, new Geometry.PolygonOffsetService(), _config);

    /// <summary>The pass done keeps its own clearance from the fence beside it (0.8 m, the U-turn distance 1 m) and
    /// only on it (Sourcery on fork #511): the rest of the way keeps the U-turn distance, as any way. Held to the
    /// pass's clearance all along, the implement's corner 0.6 m from the bay's east fence was taken.</summary>
    [Test]
    public void The_check_again_holds_the_way_off_the_pass_done_to_the_U_turn_distance()
    {
        var (near, field) = WayBackAlongByHand(apexE: 97.0);
        bool fits = Creation().HeadlandWayFits(near, _headland, field, out string why, _coverage.IsPointCovered);
        TestContext.Out.WriteLine(why);
        Assert.That(fits, Is.False, "the implement's corner within 1 m of the bay's east fence");
        Assert.That(why, Does.StartWith("the implement comes "));

        var (clear, _) = WayBackAlongByHand(apexE: 95.5);
        Assert.That(Creation().HeadlandWayFits(clear, _headland, field, out string whyClear, _coverage.IsPointCovered), Is.True,
            "1 m and more off the bay's fences, and on the pass 0.8 m from the fence beside it: " + whyClear);
    }

    /// <summary>The pass to drive back along is asked of the job's map again when the way is checked (Sourcery on
    /// fork #511): a job begun or replaced since the search has it to do, and with no job's map nothing says it
    /// is worked.</summary>
    [Test]
    public void The_check_again_refuses_a_way_back_along_a_pass_no_longer_worked()
    {
        var (way, field) = WayBackAlongByHand(apexE: 95.5);
        var creation = Creation();
        Assert.That(creation.HeadlandWayFits(way, _headland, field, out string why, (_, _) => false), Is.False);
        Assert.That(why, Is.EqualTo("the pass to drive back along is no longer worked end to end"));
        Assert.That(creation.HeadlandWayFits(way, _headland, field, out why), Is.False);
        Assert.That(why, Is.EqualTo("no job's map to show the pass to drive back along is worked"));
        Assert.That(creation.HeadlandWayFits(way, _headland, field, out why, _coverage.IsPointCovered), Is.True, why);
    }
}
