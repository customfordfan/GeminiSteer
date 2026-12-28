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
using AgOpenWeb.Services;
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

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// A lateral move (the on-screen lateral buttons, the nudge flyout's Pass buttons) goes to the
/// next pass and keeps the nudge, as AgOpenGPS's BuildManualYouLateral only changes the pass. It
/// used to zero the nudge, so a line nudged onto the crop lost that on the next pass.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class LateralMoveTests
{
    private readonly PipelineIntents _intents = new();
    private GpsService _gpsService = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;
    private CaptureLogger _log = null!;

    private sealed class CaptureLogger : ILogger<GpsPipelineService>
    {
        public readonly List<string> Messages = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter) => Messages.Add($"{logLevel}: {formatter(state, ex)}");
        private sealed class NullScope : IDisposable { public static readonly NullScope Instance = new(); public void Dispose() { } }
    }

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        config.Vehicle.AntennaPivot = 0;
        config.Vehicle.AntennaOffset = 0;
        config.Vehicle.AntennaHeight = 0;
        config.Tool.Width = 6;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 600);

        _gpsService = new GpsService();
        _gpsService.Start();

        var toolPosition = new ToolPositionService(config);
        var coverage = new CoverageMapService(config);
        var sectionControl = new SectionControlService(toolPosition, coverage, config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gpsService, config);

        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));

        _pipeline = new GpsPipelineService(
            _gpsService, toolPosition, new TrackGuidanceService(),
            sectionControl, coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    Substitute.For<AgOpenWeb.Services.Geometry.IPolygonOffsetService>(), config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
                NullLogger<YouTurnStateMachine>.Instance, config),
            Substitute.For<IAudioService>(),
            _intents,
            headingFusion,
            _log = new CaptureLogger(),
            config,
            new PositionEstimator());

        _pipeline.SetLocalPlane(new LocalPlane( new Wgs84(43.7128, -74.006), new SharedFieldProperties()));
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

    private GuidanceSnapshot Cycle(double headingDeg = 0)
    {
        _gpsService.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position { Latitude = 43.7128, Longitude = -74.006, Heading = headingDeg, Speed = 2 },
            FixQuality = 4,
            IsValid = true,
        });
        return _results[^1].Guidance!;
    }

    [Test]
    public void Moving_a_pass_keeps_the_nudge()
    {
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(true);
        Cycle();
        _intents.RequestGuidanceNudge(0.3);
        var nudged = Cycle();

        _intents.RequestGuidanceSnap(left: false);
        var moved = Cycle();

        Assert.Multiple(() =>
        {
            Assert.That(moved.HowManyPathsAway, Is.EqualTo(nudged.HowManyPathsAway + 1));
            Assert.That(moved.NudgeOffset, Is.EqualTo(nudged.NudgeOffset).Within(1e-9));
            Assert.That(moved.NudgeOffset, Is.EqualTo(0.3).Within(1e-9));
        });
    }

    // The line moves a whole pass with no turn, and a tap on the lateral button is easy to miss: the
    // operator is told and the log a bug report carries says so (a report of the line moving to the
    // next pass with the tractor standing still had nothing in its log to show what moved it).
    [Test]
    public void A_lateral_move_is_told_and_logged()
    {
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(true);
        Cycle();
        Assert.That(_results[^1].PassNotice, Is.Null, "nothing to tell before a move");

        _intents.RequestGuidanceSnap(left: false);
        Cycle();
        var right = _results[^1].PassNotice;
        _intents.RequestGuidanceSnap(left: true);
        Cycle();
        var left = _results[^1].PassNotice;
        Cycle();

        Assert.Multiple(() =>
        {
            Assert.That(right, Is.EqualTo("Line moved one pass right: now on pass 2R"));
            Assert.That(left, Is.EqualTo("Line moved one pass left: now on pass 1R"));
            Assert.That(_results[^1].PassNotice, Is.Null, "told once");
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Lateral move right: pass 1R -> 2R"));
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Lateral move left: pass 2R -> 1R"));
        });
    }

    // Every nudge is told and logged, with what the nudge is after it (fork only): a tester's line ran 1 m right of
    // its passes all day and neither the screen nor the dump's log said whether it had been nudged (3 Dec 2026).
    [Test]
    public void A_nudge_and_a_reset_are_told_and_logged()
    {
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(true);
        Cycle();
        Assert.That(_results[^1].PassNotice, Is.Null, "a line with no nudge opens without a word");

        var told = new List<string?>();
        foreach (var (metres, reset) in new[] { (0.2, false), (-0.2, false), (1.0, false), (0.0, true), (0.0, true) })
        {
            if (reset) _intents.RequestGuidanceResetNudge();
            else _intents.RequestGuidanceNudge(metres);
            Cycle();
            told.Add(_results[^1].PassNotice);
        }
        Cycle();

        Assert.Multiple(() =>
        {
            Assert.That(told, Is.EqualTo(new[]
            {
                "Line nudged 20 cm right: now 20 cm>",
                "Line nudged 20 cm left: back on its passes",
                "Line nudged 100 cm right: now 100 cm>",
                "Nudge reset: the line is back on its passes (it was 100 cm>)",
                "Nudge reset: the line was not nudged",
            }));
            Assert.That(_results[^1].PassNotice, Is.Null, "told once");
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Nudge right 20 cm: 0.000 -> 0.200 m (+ right of A to B), pass 1R"));
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Nudge left 20 cm: 0.200 -> 0.000 m (+ right of A to B), pass 1R"));
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Nudge reset: 1.000 -> 0 m (+ right of A to B), pass 1R"));
        });
    }

    // A line chosen with a nudge kept on it says so once (fork only): the line the tester opened on 3 Dec 2026 came
    // with 1 m it had not been given that day, and the pass label's "100 cm>" was the only sign.
    [Test]
    public void A_line_chosen_with_a_nudge_says_so_once_and_the_log_says_what_every_line_opens_with()
    {
        var track = Models.Track.Track.FromABLine("A+ 15:45", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: -50, nudgeOffset: 1.0);
        Cycle();
        var opened = _results[^1].PassNotice;

        _pipeline.SetActiveTrack(track, passNumber: -50, nudgeOffset: 1.0);   // the same line pushed again (a setting changed)
        Cycle();
        var pushedAgain = _results[^1].PassNotice;

        var plain = Models.Track.Track.FromABLine("AB 2", new Vec3(5, -100, 0), new Vec3(5, 100, 0));
        _pipeline.SetActiveTrack(plain, passNumber: 3, nudgeOffset: 0.002);   // under what the pass label shows
        Cycle();

        Assert.Multiple(() =>
        {
            Assert.That(opened, Is.EqualTo("Line A+ 15:45 is nudged 100 cm>, as it was left: tap the nudge in the AB line options to reset it"));
            Assert.That(pushedAgain, Is.Null, "the same line pushed again is not chosen again");
            Assert.That(_results[^1].PassNotice, Is.Null, "no nudge to tell");
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Line 'A+ 15:45' chosen: pass 50L, nudge 1.000 m (+ right of A to B)"));
            Assert.That(_log.Messages, Does.Contain("Information: [Guidance] Line 'AB 2' chosen: pass 4R, nudge 0.002 m (+ right of A to B)"));
            Assert.That(_log.Messages.Count(m => m.Contains("Line 'A+ 15:45' chosen")), Is.EqualTo(1));
        });
    }

    // After Sourcery's review of fork #479 (6 Dec 2026): every note of one cycle is told, in the order it came. One slot
    // kept the last, so a line chosen nudged and a lateral move, or a nudge and a reset, drained in one cycle told only
    // the second.
    [Test]
    public void Every_note_of_one_cycle_is_told_in_its_order()
    {
        _pipeline.SetActiveTrack(Models.Track.Track.FromABLine("AB", new Vec3(5, -100, 0), new Vec3(5, 100, 0)), 0, 0);
        _pipeline.SetAutoSteerEngaged(true);
        Cycle();                                          // driving A to B, as on the line chosen next
        var track = Models.Track.Track.FromABLine("A+ 15:45", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 1.0);
        _intents.RequestGuidanceSnap(left: false);
        Cycle();
        var chosenAndMoved = _results[^1].PassNotice;

        _intents.RequestGuidanceNudge(0.2);
        _intents.RequestGuidanceResetNudge();
        Cycle();
        var nudgedAndReset = _results[^1].PassNotice;
        Cycle();

        Assert.Multiple(() =>
        {
            Assert.That(chosenAndMoved, Is.EqualTo("Line A+ 15:45 is nudged 100 cm>, as it was left: tap the nudge in the AB line "
                + "options to reset it. Line moved one pass right: now on pass 2R"));
            Assert.That(nudgedAndReset, Is.EqualTo("Line nudged 20 cm right: now 120 cm>. "
                + "Nudge reset: the line is back on its passes (it was 120 cm>)"));
            Assert.That(_results[^1].PassNotice, Is.Null, "told once");
        });
    }

    // The nudge in a note is the pass label's: from the driver's seat (a line driven B to A has its sides the other
    // way round), in the display's units, rounded as the page rounds (a half up, where it was rounded half to even).
    [Test]
    public void A_nudge_is_told_as_the_pass_label_shows_it()
    {
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetAutoSteerEngaged(true);
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.3);   // 30 cm right of A to B
        Cycle(headingDeg: 180);                                               // driven B to A: on the driver's left
        var chosen = _results[^1].PassNotice;
        _intents.RequestGuidanceNudge(0.2);                                   // the driver's right
        var south = Cycle(headingDeg: 180);
        var nudged = _results[^1].PassNotice;

        _pipeline.SetActiveTrack(Models.Track.Track.FromABLine("CD", new Vec3(5, -100, 0), new Vec3(5, 100, 0)), 0, 0);
        Cycle();
        _intents.RequestGuidanceNudge(0.125);                                 // half a centimetre past 12
        Cycle();
        var tie = _results[^1].PassNotice;
        _intents.RequestGuidanceResetNudge();
        Cycle();

        ConfigurationStore.Instance.IsMetric = false;
        _intents.RequestGuidanceNudge(0.254);                                 // 10 in
        Cycle();
        var imperial = _results[^1].PassNotice;

        Assert.Multiple(() =>
        {
            Assert.That(south.IsHeadingSameWay, Is.False);
            Assert.That(chosen, Is.EqualTo("Line AB is nudged <30 cm, as it was left: tap the nudge in the AB line options to reset it"));
            Assert.That(nudged, Is.EqualTo("Line nudged 20 cm right: now <10 cm"));
            Assert.That(tie, Is.EqualTo("Line nudged 13 cm right: now 13 cm>"));
            Assert.That(imperial, Is.EqualTo("Line nudged 10 in right: now 10 in>"));
        });
    }

    // The pass label, as AgOpenGPS's DrawTrackInfo: an arrow for the way you drive along the line
    // (↑ A→B, ↓ B→A) and the pass, counted from 1 either side of the reference line.
    [TestCase(0.0, 0, "↑1R")]
    [TestCase(0.0, 2, "↑3R")]
    [TestCase(0.0, -1, "↑1L")]
    [TestCase(180.0, 0, "↓1R")]
    public void Pass_label_shows_the_way_you_drive_and_the_pass(double headingDeg, int pass, string label)
    {
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: pass, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(true);
        GuidanceSnapshot g = null!;
        for (int i = 0; i < 3; i++)
        {
            _gpsService.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position { Latitude = 43.7128, Longitude = -74.006, Heading = headingDeg, Speed = 2 },
                FixQuality = 4,
                IsValid = true,
            });
            g = _results[^1].Guidance!;
        }
        Assert.That(g.CurrentLineLabel, Is.EqualTo(label));
    }

    private GuidanceSnapshot FreeDriveAt(double eastMetres)
    {
        double lon = -74.006 + eastMetres / (111320.0 * Math.Cos(43.7128 * Math.PI / 180));
        _gpsService.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position { Latitude = 43.7128, Longitude = lon, Heading = 0, Speed = 0.1 },
            FixQuality = 4,
            IsValid = true,
        });
        return _results[^1].Guidance!;
    }

    // As AgOpenGPS, the pass shown is picked again at most every 0.66 s, so it doesn't flick
    // between two passes when the tractor is halfway; a new track is picked at once.
    [Test]
    public void Pass_shown_is_picked_again_at_most_every_0_66_s()
    {
        // Real time: the pipeline's GPS handling waits on the clock, which a test clock stalls.
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(false);
        Assert.That(FreeDriveAt(4).HowManyPathsAway, Is.EqualTo(0), "picked at once on a new track");

        Assert.That(FreeDriveAt(10).HowManyPathsAway, Is.EqualTo(0), "not again within 0.66 s");

        System.Threading.Thread.Sleep(700);
        Assert.That(FreeDriveAt(10).HowManyPathsAway, Is.EqualTo(1), "picked again after 0.66 s");
    }

    // Where the tool will land: the pass's centre, without the tool shift the tractor's line has.
    // The map draws the tool's width along it (AgOpenGPS's shadow on the current line).
    [Test]
    public void Tool_pass_is_the_pass_centre_the_line_is_beside_it()
    {
        ConfigurationStore.Instance.Tool.Offset = 0.8;
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(true);
        GuidanceSnapshot g = null!;
        for (int i = 0; i < 3; i++) g = FreeDriveAt(2);

        Assert.Multiple(() =>
        {
            Assert.That(g.ToolPass, Is.Not.Null);
            Assert.That(g.ToolPass!.All(p => Math.Abs(p.Easting - 3.0) < 1e-6), "the pass centre, half the 6 m tool right of the line");
            Assert.That(g.DisplayTrack!.Points.All(p => Math.Abs(p.Easting - 2.2) < 1e-6), "the tractor's line, the 0.8 m offset to the left");
        });
    }
}
