// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// Tool › Tram › Highlight tram passes (fork only): the GPS cycle makes the line of every tram pass near the pass shown,
/// one in every tram width over the pass width counted from the first highlighted pass, as it makes the extra guidelines,
/// and says whether the pass shown is one. Drawing only: nothing steered changes.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class TramPassHighlightTests
{
    private GpsService _gpsService = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;

    // The tractor's place east of the origin, in degrees of longitude per metre at 43.7128° N.
    private const double LonPerMetre = 1.0 / (111_320.0 * 0.72286);

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        config.Vehicle.AntennaPivot = 0;
        config.Vehicle.AntennaOffset = 0;
        config.Vehicle.AntennaHeight = 0;
        config.Tool.Width = 3;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 300);
        config.Tool.Offset = 0;
        config.Tool.Overlap = 0;
        config.Tram.TramWidth = 24; // a 3 m drill and a 24 m sprayer: every 8th pass
        config.Tram.HighlightPasses = true;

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
            new PipelineIntents(),
            headingFusion,
            NullLogger<GpsPipelineService>.Instance,
            config,
            new PositionEstimator());

        _pipeline.SetLocalPlane(new LocalPlane(new Wgs84(43.7128, -74.006), new SharedFieldProperties()));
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

    // The tractor east of the origin heading north, on pass `pass` of `track` (AutoSteer on) or wherever it is (off).
    private GuidanceSnapshot Cycle(Models.Track.Track track, int pass, bool engaged = true, double eastM = 0)
    {
        _pipeline.SetActiveTrack(track, passNumber: pass, nudgeOffset: 0);
        _pipeline.SetAutoSteerEngaged(engaged);
        for (int i = 0; i < 3; i++)
            _gpsService.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                    { Latitude = 43.7128, Longitude = -74.006 + eastM * LonPerMetre, Heading = 0, Speed = 3 },
                FixQuality = 4,
                IsValid = true,
            });
        return _results[^1].Guidance!;
    }

    private static Models.Track.Track AbLine() => new()
    {
        Name = "AB",
        Points = new List<Vec3> { new(0, -100, 0), new(0, 100, 0) },
        Type = Models.Track.TrackType.ABLine,
    };

    private static double[] Eastings(TramPassLines tram) =>
        tram.Lines.Select(l => Math.Round(l.Average(p => p.Easting), 2)).ToArray();

    [Test]
    public void Every_eighth_pass_from_the_first_is_drawn_near_the_pass_shown()
    {
        var g = Cycle(AbLine(), pass: 3); // 4R
        Assert.That(g.TramPasses, Is.Not.Null);
        var tram = g.TramPasses!;
        Assert.Multiple(() =>
        {
            Assert.That(tram.Every, Is.EqualTo(8));
            Assert.That(tram.OnPassShown, Is.False, "4R is not a tram pass");
            // 16L, 8L, 1R, 9R, 17R, 25R: passes -16, -8, 0, 8, 16, 24, pass n's centre (n + ½) × 3 m from the line
            // (PassGeometry: the line is the edge between 1L and 1R).
            Assert.That(Eastings(tram), Is.EqualTo(new[] { -46.5, -22.5, 1.5, 25.5, 49.5, 73.5 }));
            Assert.That(tram.Lines.All(l => l.Count == 2), Is.True, "an AB line's two points, as the extra guidelines");
        });
    }

    [Test]
    public void On_a_tram_pass_the_pass_shown_is_told_and_left_out_of_the_lines()
    {
        var tram = Cycle(AbLine(), pass: 8).TramPasses!; // 9R
        Assert.Multiple(() =>
        {
            Assert.That(tram.OnPassShown, Is.True);
            Assert.That(Eastings(tram), Does.Not.Contain(25.5), "the pass shown is drawn by its own line");
        });
    }

    [Test]
    public void The_first_highlighted_pass_moves_them_across()
    {
        ConfigurationStore.Instance.Tram.HighlightFirstPass = 3; // 3R, 11R, 6L ...
        var tram = Cycle(AbLine(), pass: 3).TramPasses!;
        Assert.Multiple(() =>
        {
            Assert.That(tram.OnPassShown, Is.False, "pass 3 is 4R");
            Assert.That(Eastings(tram), Is.EqualTo(new[] { -40.5, -16.5, 7.5, 31.5, 55.5, 79.5 }));
        });
        tram = Cycle(AbLine(), pass: 2).TramPasses!;
        Assert.That(tram.OnPassShown, Is.True, "3R");
    }

    [Test]
    public void The_same_lines_are_kept_until_the_pass_or_a_setting_changes()
    {
        var line = AbLine();
        var first = Cycle(line, pass: 3).TramPasses;
        var again = Cycle(line, pass: 3).TramPasses;
        Assert.That(again, Is.SameAs(first), "nothing made again for each fix");
        ConfigurationStore.Instance.Tram.TramWidth = 21;
        var seventh = Cycle(line, pass: 3).TramPasses!;
        Assert.That(seventh, Is.Not.SameAs(first));
        Assert.That(seventh.Every, Is.EqualTo(7), "a 21 m sprayer");
    }

    [Test]
    public void Switched_off_or_with_under_two_passes_in_the_tram_width_nothing_is_highlighted()
    {
        ConfigurationStore.Instance.Tram.HighlightPasses = false;
        Assert.That(Cycle(AbLine(), pass: 3).TramPasses, Is.Null, "off by definition in a profile, switched off here");

        ConfigurationStore.Instance.Tram.HighlightPasses = true;
        ConfigurationStore.Instance.Tram.TramWidth = 4;
        Assert.That(Cycle(AbLine(), pass: 3).TramPasses, Is.Null, "4 m over a 3 m pass is under two passes");
    }

    [Test]
    public void With_AutoSteer_off_the_pass_nearest_the_tractor_is_the_pass_shown()
    {
        var tram = Cycle(AbLine(), pass: 0, engaged: false, eastM: 25.7).TramPasses!; // on 9R
        Assert.Multiple(() =>
        {
            Assert.That(tram.OnPassShown, Is.True, "9R, where the tractor is");
            Assert.That(Eastings(tram), Is.EqualTo(new[] { -46.5, -22.5, 1.5, 49.5, 73.5, 97.5 }));
        });
    }

    [Test]
    public void On_a_curve_each_tram_pass_is_the_curve_moved_across()
    {
        var curve = new Models.Track.Track
        {
            Name = "Curve",
            Points = Enumerable.Range(0, 41).Select(i => new Vec3(0, -100 + 5 * i, 0)).ToList(),
            Type = Models.Track.TrackType.Curve,
        };
        var tram = Cycle(curve, pass: 3).TramPasses!;
        Assert.Multiple(() =>
        {
            Assert.That(tram.Lines, Has.Count.EqualTo(6));
            Assert.That(tram.Lines.All(l => l.Count > 2), Is.True, "the curve's points");
            Assert.That(tram.Lines[3].All(p => Math.Abs(p.Easting - 25.5) < 0.01), Is.True, "9R: 25.5 m across all along");
        });
    }
}
