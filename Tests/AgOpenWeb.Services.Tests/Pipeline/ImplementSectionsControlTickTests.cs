// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tool;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The control tick switches a trailed implement's sections and paints its coverage where its own GPS puts it (fork
/// only; Network IO › Implement GPS › <i>Sections and painting where it really is</i>): the model's working centre and
/// heading turned about the pin by the turn <see cref="ImplementSectionHeading"/> holds. The tool's position itself
/// stays the model's. How the turn is measured: <c>ImplementGpsSectionsTests</c> (ViewModels).
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class ImplementSectionsControlTickTests
{
    [SetUp]
    public void SetUp() => ConfigurationStore.SetInstance(new ConfigurationStore());

    [TearDown]
    public void TearDown() => ConfigurationStore.SetInstance(new ConfigurationStore());

    [Test]
    public void The_sections_are_given_the_models_place_turned_about_the_pin()
    {
        var tool = Substitute.For<IToolPositionService>();
        var sections = Substitute.For<ISectionControlService>();
        var estimator = Substitute.For<IPositionEstimator>();
        estimator.GetLatestSnapshot().Returns(new PoseSnapshot(new Vec2(0, 5), 0, 3, 0, 0, 0));
        estimator.GetPose(1).Returns(new InterpolatedPose(new Vec2(0, 5), 0, 3, 0));
        tool.HitchPosition.Returns(new Vec3(0, 3, 0));
        tool.ToolPosition.Returns(new Vec3(0, 0, 0));
        tool.ToolHeading.Returns(0.0);
        var heading = new ImplementSectionHeading();
        double d = 2.0 * Math.PI / 180;
        var tick = new ControlTick(tool, sections, Substitute.For<IAutoSteerService>(), estimator, heading);
        tick.Run(1);   // the model's place
        heading.Set(d, Environment.TickCount64);
        estimator.GetPose(2).Returns(new InterpolatedPose(new Vec2(0, 5), 0, 3, 0));

        tick.Run(2);

        sections.Received(1).Update(
            Arg.Is<Vec3>(p => Math.Abs(p.Easting + 3 * Math.Sin(d)) < 1e-9 && Math.Abs(p.Northing - (3 - 3 * Math.Cos(d))) < 1e-9),
            Arg.Is<double>(h => Math.Abs(h - d) < 1e-12), Arg.Is(0.0), Arg.Is(3.0));
    }

    [Test]
    public void A_turn_two_seconds_old_or_none_leaves_the_sections_on_the_model()
    {
        var tool = Substitute.For<IToolPositionService>();
        var sections = Substitute.For<ISectionControlService>();
        var estimator = Substitute.For<IPositionEstimator>();
        estimator.GetLatestSnapshot().Returns(new PoseSnapshot(new Vec2(0, 5), 0, 3, 0, 0, 0));
        estimator.GetPose(Arg.Any<long>()).Returns(new InterpolatedPose(new Vec2(0, 5), 0, 3, 0));
        tool.HitchPosition.Returns(new Vec3(0, 3, 0));
        tool.ToolPosition.Returns(new Vec3(0, 0, 0));
        tool.ToolHeading.Returns(0.0);
        var heading = new ImplementSectionHeading();
        var tick = new ControlTick(tool, sections, Substitute.For<IAutoSteerService>(), estimator, heading);

        tick.Run(1);   // none set
        heading.Set(0.03, Environment.TickCount64 - ImplementSectionHeading.StaleMs - 100);   // the host loop held up
        tool.HitchPosition.Returns(new Vec3(0, 4, 0));   // a metre on: enough way for the whole turn, were it used
        tick.Run(2);

        sections.Received(2).Update(new Vec3(0, 0, 0), 0.0, 0, 3);

        // Sourcery on fork #654: the same metre with the turn fresh turns the sections, so the stale one is what was
        // left out above (without the way driven, no turn would have been given either way)
        heading.Set(0.03, Environment.TickCount64);
        tool.HitchPosition.Returns(new Vec3(0, 5, 0));
        tick.Run(3);
        sections.Received(1).Update(Arg.Any<Vec3>(), Arg.Is<double>(h => Math.Abs(h - 0.03) < 1e-12), Arg.Is(0.0), Arg.Is(3.0));
    }

    // T, 27 Dec 2026: the recording never changes source by itself. With the receiver meant to be followed and not,
    // the tick has the sections paint nothing; only the operator's own switching it off records without it.
    [Test]
    public void With_the_receiver_missing_nothing_is_painted_until_it_is_followed_or_switched_off()
    {
        var tool = Substitute.For<IToolPositionService>();
        var sections = Substitute.For<ISectionControlService>();
        var estimator = Substitute.For<IPositionEstimator>();
        estimator.GetLatestSnapshot().Returns(new PoseSnapshot(new Vec2(0, 5), 0, 3, 0, 0, 0));
        estimator.GetPose(Arg.Any<long>()).Returns(new InterpolatedPose(new Vec2(0, 5), 0, 3, 0));
        var store = new ConfigurationStore();
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolTrailing = true;
        store.Connections.ImplementGpsEnabled = true;
        var heading = new ImplementSectionHeading(store);
        var tick = new ControlTick(tool, sections, Substitute.For<IAutoSteerService>(), estimator, heading);

        tick.Run(1); // never come up
        Assert.That(sections.ImplementPlaceMissing, Is.True);

        heading.Set(0, Environment.TickCount64, followed: true); // followed, dead in line with the model
        tick.Run(2);
        Assert.That(sections.ImplementPlaceMissing, Is.False);

        heading.Set(0, Environment.TickCount64); // lost
        tick.Run(3);
        Assert.That(sections.ImplementPlaceMissing, Is.True);

        store.Connections.ImplementGpsEnabled = false; // the operator chooses the tractor's set-up
        tick.Run(4);
        Assert.That(sections.ImplementPlaceMissing, Is.False);
    }

    // 17 Dec 2026 (T): no gentle move. The turn is the host loop's at once, and the model's at once when it has gone
    // stale (the host loop held up, the tractor's GPS silent).
    [Test]
    public void A_turn_gone_stale_is_the_model_at_once()
    {
        var heading = new ImplementSectionHeading();
        double d = 2.0 * Math.PI / 180;
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        heading.Set(d, now);
        Assert.That(heading.Place(new Vec3(0, 0, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12), "at once");

        long stale = now + ImplementSectionHeading.StaleMs + 100;
        Assert.That(heading.Place(new Vec3(0, 0.02, 0), tool, 0, 2, stale), Is.EqualTo((tool, 0.0)),
            "the model's place, standing or driving");
    }

    [Test]
    public void The_tick_follows_the_host_loops_turn_at_once_and_so_does_another_implement()
    {
        var heading = new ImplementSectionHeading();
        double d = 2.0 * Math.PI / 180;
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        heading.Set(0, now);
        heading.Place(new Vec3(0, 0, 0), tool, 0, 2, now);
        heading.Set(d, now);
        Assert.That(heading.Place(new Vec3(0, 0.02, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));

        heading.Forget();   // another implement, or not trailed
        Assert.That(heading.Place(new Vec3(0, 0.02, 0), tool, 0, 0, now), Is.EqualTo((tool, 0.0)), "at once, standing too");
    }

    // Sourcery on fork #654: another tool profile loaded put the sections back on the model only once the host loop had
    // looked (a tractor fix or its 5 Hz look); the ticks between were given the last implement's turn.
    [Test]
    public void A_turn_of_another_tool_profile_is_not_given_to_the_sections_whatever_the_host_loop_has_seen()
    {
        var store = new ConfigurationStore { ActiveToolProfileName = "Gaspardo Diretta" };
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolTrailing = true;
        var heading = new ImplementSectionHeading(store);
        double d = 2.0 * Math.PI / 180;
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        heading.Set(d, now);
        double n = 0;
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));

        store.ActiveToolProfileName = "Barra pulverizador";
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now), Is.EqualTo((tool, 0.0)),
            "the model's place at once, with no host loop between");

        // the host loop's next turn is the new implement's own, followed at once
        heading.Set(d, now);
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));
    }

    // Sourcery on fork #654: the host loop's turn come back to 0 was set for no tool profile, so with the tick still easing
    // back from the last turn, another profile in use before the host loop had looked had that turn eased out on it.
    [Test]
    public void A_turn_come_back_to_0_is_still_the_last_tool_profiles()
    {
        var store = new ConfigurationStore { ActiveToolProfileName = "Gaspardo Diretta" };
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolTrailing = true;
        var heading = new ImplementSectionHeading(store);
        double d = 2.0 * Math.PI / 180;
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        heading.Set(d, now);
        double n = 0;
        heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now);
        heading.Set(0, now);   // the host loop's turn back at 0
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now), Is.EqualTo((tool, 0.0)),
            "the model's at once");

        store.ActiveToolProfileName = "Barra pulverizador";
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now), Is.EqualTo((tool, 0.0)),
            "the model's place at once, with no host loop between");
    }

    // Sourcery on fork #654: the tool profile in use changed in place from a trailed to a fixed tool (Tool › Type) kept the
    // sections turned until the host loop had looked (a tractor fix or its 5 Hz look).
    [Test]
    public void A_tool_changed_in_place_to_a_fixed_one_has_its_sections_on_the_model_at_the_next_tick()
    {
        var store = new ConfigurationStore { ActiveToolProfileName = "Gaspardo Diretta" };
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolTrailing = true;
        var heading = new ImplementSectionHeading(store);
        double d = 2.0 * Math.PI / 180;
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        heading.Set(d, now);
        double n = 0;
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));

        store.Tool.IsToolTrailing = false;
        store.Tool.IsToolRearFixed = true;
        Assert.Multiple(() =>
        {
            Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now), Is.EqualTo((tool, 0.0)),
                "the model's place at once, the same profile, with no host loop between");
            Assert.That(heading.PlacedRad, Is.EqualTo(0), "and told so");
        });

        // trailed again, the turn the host loop still asks for is used again
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolTrailing = true;
        Assert.That(heading.Place(new Vec3(0, n += 0.02, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));
    }

    [Test]
    public void Another_field_or_implement_is_the_model_at_once_and_the_next_turn_is_followed_at_once()
    {
        var heading = new ImplementSectionHeading();
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        double d = 2.0 * Math.PI / 180;
        heading.Set(d, now);
        Assert.That(heading.Place(new Vec3(0, 0.02, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));

        heading.Forget();   // another field
        Assert.That(heading.Place(new Vec3(3, 0.02, 0), tool, 0, 2, now), Is.EqualTo((tool, 0.0)));
        heading.Set(d, now);   // and the turn measured in it
        Assert.That(heading.Place(new Vec3(3, 0.04, 0), tool, 0, 2, now).Heading, Is.EqualTo(d).Within(1e-12));
        Assert.That(heading.PlacedRad, Is.EqualTo(d).Within(1e-12));
    }

    // Sourcery on fork #654: with the host loop held up, Network IO went on saying the sections followed the implement's
    // GPS while the tick had eased back to the model, and then went on showing the last offset the host loop published.
    [Test]
    public void A_view_older_than_the_ticks_stale_time_is_told_as_the_tick_places_the_sections()
    {
        var view = new ImplementSectionsView(true, true, 2.0, -0.1, 10_000);
        var placed = view.AsPlaced(true, 1.5, -0.08);
        Assert.Multiple(() =>
        {
            Assert.That(view.IsStaleAt(10_000 + ImplementSectionHeading.StaleMs), Is.False);
            Assert.That(view.IsStaleAt(10_001 + ImplementSectionHeading.StaleMs), Is.True);
            Assert.That(placed.Following, Is.False);
            Assert.That(placed.On, Is.True, "still switched on");
            Assert.That(placed.DiffDeg, Is.EqualTo(1.5), "the tick's turn, not the host loop's last");
            Assert.That(placed.AcrossM, Is.EqualTo(-0.08));
            Assert.That(ImplementSectionsView.Off.AsPlaced(false, 0, 0), Is.SameAs(ImplementSectionsView.Off), "nothing made for it");
            Assert.That(view.AsPlaced(false, 1.5, -0.08).On, Is.False, "the option switched off meanwhile");
        });
    }

    [Test]
    public void The_turn_the_tick_places_by_is_told()
    {
        var heading = new ImplementSectionHeading();
        long now = Environment.TickCount64;
        var tool = new Vec3(0, -3, 0);
        Assert.That(heading.PlacedRad, Is.EqualTo(0), "the model's place to start");
        heading.Set(0.03, now);
        heading.Place(new Vec3(0, 0, 0), tool, 0, 2, now);
        Assert.That(heading.PlacedRad, Is.EqualTo(0.03).Within(1e-12));
    }

    // A 6 m trailed implement driven 60 m north, painting with every section on: turned 5 degrees clockwise about the
    // pin, 3 m ahead of its working centre, its strip lies 26 cm left of the model's.
    [TestCase(true)]
    [TestCase(false)]
    public void The_painted_strip_is_where_the_implement_works(bool turned)
    {
        var config = ConfigurationStore.Instance;
        config.Tool.IsToolTrailing = true;
        config.Tool.IsToolTBT = false;
        config.Tool.IsToolRearFixed = false;
        config.Tool.IsToolFrontFixed = false;
        config.Tool.TrailingHitchLength = 3;
        config.Tool.TrailingToolToPivotLength = 0;
        config.Tool.Offset = 0;
        config.Tool.Overlap = 0;
        config.NumSections = 4;
        for (int i = 0; i < 4; i++) config.Tool.SetSectionWidth(i, 150);
        var tool = new ToolPositionService(config);
        var coverage = new CoverageMapService(config);
        coverage.SetFieldBounds(-100, 100, -100, 200);
        var sections = new SectionControlService(tool, coverage, config) { TickHz = 100 };
        sections.MasterState = SectionMasterState.Auto;
        sections.SetAllSections(SectionButtonState.On);
        var estimator = new PositionEstimator();
        var heading = new ImplementSectionHeading();
        var tick = new ControlTick(tool, sections, Substitute.For<IAutoSteerService>(), estimator, turned ? heading : null);
        double d = 5.0 * Math.PI / 180;

        long perTick = Clock.Current.Frequency / 100;
        const double speed = 3.0;
        for (int i = 0; i < 2200; i++)
        {
            long ts = i * perTick;
            if (i % 10 == 0)
            {
                estimator.UpdateFromGps(new PoseSnapshot(new Vec2(0, speed * i / 100.0), 0, speed, 0, 0, ts));
                heading.Set(d, Environment.TickCount64);   // the host loop, once per tractor fix
            }
            tick.Run(ts);
        }

        Assert.That(tool.ToolPosition.Easting, Is.EqualTo(0).Within(1e-6), "the model trails straight behind");
        Assert.That(coverage.IsPointCovered(0, 30), Is.True, "painted");
        // the model's strip is -3 to +3 m; turned, it is -3.25 to +2.73 m
        Assert.Multiple(() =>
        {
            Assert.That(coverage.IsPointCovered(2.88, 30), Is.EqualTo(!turned), "inside the model's right edge only");
            Assert.That(coverage.IsPointCovered(-3.13, 30), Is.EqualTo(turned), "outside the model's left edge, under the implement");
        });
    }
}
