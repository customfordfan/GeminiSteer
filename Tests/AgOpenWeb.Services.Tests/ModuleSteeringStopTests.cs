// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// A steer module set to Button (or None) takes the app's PGN 254 status 0 for the screen's
/// button, so reversing with AutoSteer on and Steer in reverse off stops it: the app pauses the
/// steering, the AiO latches its switch off and reports "not steering", and the app said "Steer
/// module stopped steering (kickout, switch or button)". A tester in an olive grove looked at his
/// hands and his button twice, with the pressure at 12 % and the AiO's own log saying "by the
/// program" (4 Dec 2026). The stop is now named by the pause that caused it.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore and Clock are singletons.
public class ModuleSteeringStopTests
{
    private static AutoSteerConfig Config(int externalEnable, bool pressure = false)
        => new() { ExternalEnable = externalEnable, PressureSensorEnabled = pressure, PressureTripPoint = 65 };

    // What the module is told: the status byte of the last PGN 254 of a few control ticks (a status
    // just sent is held for three ticks, AutoSteerService.SteerStatusHoldTicks). 1 steer, 0 don't.
    private static byte SteerStatusSent(IUdpCommunicationService udp, AutoSteerService svc)
    {
        udp.ClearReceivedCalls();
        for (int i = 0; i <= AutoSteerService.SteerStatusHoldTicks + 1; i++) svc.SendPgnsForControlTick();
        var frames = udp.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IUdpCommunicationService.SendToModules))
            .Select(c => (byte[])c.GetArguments()[0]!)
            .Where(f => f.Length > 7 && f[3] == 254)
            .ToList();
        Assert.That(frames, Is.Not.Empty, "a PGN 254 goes out on the control tick");
        return frames[^1][7];
    }

    [Test]
    public void Reversing_with_a_button_is_named_as_the_app_s_pause()
    {
        var (reason, notice) = ModuleSteeringStop.Why(Config(2, pressure: true), 12, SteerPause.Reverse);

        Assert.That(notice, Is.EqualTo("AutoSteer off: reversing (Steer in reverse is off)"));
        Assert.That(reason, Is.EqualTo(
            "reversing (Steer in reverse is off): the app paused the steering and the steer module stopped with it, "
            + "pressure sensor 12% (trip point 65%)"));
    }

    [Test]
    public void A_direction_change_not_yet_known_is_named_too()
    {
        var (reason, notice) = ModuleSteeringStop.Why(Config(2), 0, SteerPause.DirectionUnsettled);

        Assert.That(notice, Is.EqualTo("AutoSteer off: the direction of travel was changing"));
        Assert.That(reason, Does.StartWith("the direction of travel was changing: the app paused the steering"));
    }

    [Test]
    public void With_no_switch_the_pause_leaves_AutoSteer_on_and_tells_nothing()
    {
        var (reason, notice) = ModuleSteeringStop.Why(Config(0), 0, SteerPause.Reverse);

        Assert.That(notice, Is.Null, "the module steers again when the app asks; nothing went wrong");
        Assert.That(reason, Does.StartWith("reversing (Steer in reverse is off)"));
    }

    [Test]
    public void A_switch_is_read_by_the_module_so_its_stop_is_its_own()
    {
        var (reason, notice) = ModuleSteeringStop.Why(Config(1), 0, SteerPause.Reverse);

        Assert.That(notice, Is.EqualTo(ModuleSteeringStop.ModuleStoppedNotice));
        Assert.That(reason, Is.EqualTo("steer module stopped steering (switch, button or kickout)"));
    }

    // The kickout sensor at its trip point in the second after the app paused: the module's own
    // kickout, told and sounded, with a button and with no switch (Sourcery on fork #504). Named
    // as the pause, a module with no switch said nothing at all.
    [TestCase(2)]
    [TestCase(0)]
    public void A_sensor_at_its_trip_point_is_the_module_s_kickout_whatever_the_app_paused(int externalEnable)
    {
        var (reason, notice) = ModuleSteeringStop.Why(Config(externalEnable, pressure: true), 65, SteerPause.Reverse);

        Assert.That(notice, Is.EqualTo(ModuleSteeringStop.ModuleStoppedNotice));
        Assert.That(reason, Is.EqualTo(
            "steer module stopped steering (switch, button or kickout), pressure sensor 65% (trip point 65%)"));
    }

    [Test]
    public void A_current_sensor_at_its_trip_point_is_the_module_s_kickout_too()
    {
        var current = new AutoSteerConfig { ExternalEnable = 0, CurrentSensorEnabled = true, CurrentTripPoint = 40 };

        Assert.That(ModuleSteeringStop.Why(current, 40.2, SteerPause.DirectionUnsettled).Notice,
            Is.EqualTo(ModuleSteeringStop.ModuleStoppedNotice));
        Assert.That(ModuleSteeringStop.Why(current, 39.9, SteerPause.DirectionUnsettled).Notice, Is.Null,
            "under the trip point it is the app's pause");
    }

    // A trip point of 0 is no kickout (the app's own kickout goes by the same rule), and a sensor
    // not in use is never tripped whatever the module's reading says.
    [Test]
    public void A_sensor_with_no_trip_point_or_not_in_use_is_never_tripped()
    {
        var noTripPoint = new AutoSteerConfig { ExternalEnable = 2, PressureSensorEnabled = true, PressureTripPoint = 0 };
        var notInUse = new AutoSteerConfig { ExternalEnable = 2, PressureTripPoint = 65, CurrentTripPoint = 40 };

        Assert.That(ModuleSteeringStop.Why(noTripPoint, 12, SteerPause.Reverse).Notice,
            Is.EqualTo("AutoSteer off: reversing (Steer in reverse is off)"));
        Assert.That(ModuleSteeringStop.Why(notInUse, 99, SteerPause.Reverse).Notice,
            Is.EqualTo("AutoSteer off: reversing (Steer in reverse is off)"));
    }

    [Test]
    public void With_no_pause_it_is_the_module_s_stop_as_before()
    {
        var (reason, notice) = ModuleSteeringStop.Why(Config(2, pressure: true), 41.2, SteerPause.None);

        Assert.That(notice, Is.EqualTo("Steer module stopped steering (kickout, switch or button)"));
        Assert.That(reason, Is.EqualTo(
            "steer module stopped steering (switch, button or kickout), pressure sensor 41% (trip point 65%)"));
    }

    [Test]
    public void The_service_keeps_the_pause_for_a_second_after_it_was_last_asked()
    {
        var clock = new TestClock();
        Clock.Set(clock);
        try
        {
            var config = new ConfigurationStore();
            var udp = Substitute.For<IUdpCommunicationService>();
            var svc = new AutoSteerService(new TrackGuidanceService(), udp, new GpsService(), config);
            svc.Start();
            try
            {
                svc.Engage();
                Assert.That(svc.RecentSteerPause, Is.EqualTo(SteerPause.None));
                Assert.That(SteerStatusSent(udp, svc), Is.EqualTo(1), "engaged and not paused: the module is asked to steer");

                svc.SetSteerPaused(SteerPause.Reverse);
                Assert.That(SteerStatusSent(udp, svc), Is.EqualTo(0), "the pause itself: the module is asked not to steer");
                clock.AdvanceMs(400);
                svc.SetSteerPaused(SteerPause.None);   // forward again, or AutoSteer off
                Assert.That(SteerStatusSent(udp, svc), Is.EqualTo(1), "the pause over: asked to steer again");
                clock.AdvanceMs(500);
                Assert.That(svc.RecentSteerPause, Is.EqualTo(SteerPause.Reverse),
                    "the module answers on its next PGN 253, after the pause has ended");

                // 1.1 s after the pause was last asked for and 0.7 s after it ended: the second is
                // counted from the pause, not from its end.
                clock.AdvanceMs(200);
                Assert.That(svc.RecentSteerPause, Is.EqualTo(SteerPause.None), "1.1 s on, a stop is the module's own");
            }
            finally { svc.Stop(); }
        }
        finally { Clock.Reset(); }
    }

    // The cause and the time it was last asked for are one word: read together, as written.
    [Test]
    public void A_pause_s_cause_and_its_time_are_kept_as_one()
    {
        long second = Stopwatch.Frequency;
        foreach (long at in new[] { 0L, 1L, 37 * second, 400L * 24 * 3600 * second })
        {
            foreach (var why in new[] { SteerPause.Reverse, SteerPause.DirectionUnsettled })
            {
                long stamp = AutoSteerService.PauseStamp(why, at);
                Assert.That(AutoSteerService.PauseIn(stamp, at), Is.EqualTo(why), $"{why} at {at}");
                Assert.That(AutoSteerService.PauseIn(stamp, at + second), Is.EqualTo(why), "a second on, still");
                Assert.That(AutoSteerService.PauseIn(stamp, at + second + second / 10), Is.EqualTo(SteerPause.None),
                    "1.1 s on, no more");
            }
        }
        Assert.That(AutoSteerService.PauseIn(0, 0), Is.EqualTo(SteerPause.None), "no pause yet");
    }

    // The real GPS cycle and AutoSteer service, a dual antenna (the tester's): forward 10 m
    // with AutoSteer on, then back the way it came.
    [TestCase(false, SteerPause.Reverse)]
    [TestCase(true, SteerPause.None)]
    public void Reversing_in_the_GPS_cycle_keeps_the_cause(bool steerInReverse, SteerPause expected)
    {
        const double lat0 = 43.7128, lon0 = -74.006, mPerDegLat = 111_132.0;
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        config.Vehicle.AntennaPivot = 0;
        config.Vehicle.AntennaOffset = 0;
        config.Vehicle.AntennaHeight = 0;
        config.Tool.Width = 6;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 600);
        config.Connections.IsDualGps = true;
        config.Connections.DualHeadingOffset = 0;
        config.AutoSteer.SteerInReverse = steerInReverse;

        var gps = new GpsService();
        gps.Start();
        var toolPosition = new ToolPositionService(config);
        var coverage = new CoverageMapService(config);
        var udp = Substitute.For<IUdpCommunicationService>();
        var autoSteer = new AutoSteerService(new TrackGuidanceService(), udp, gps, config);
        autoSteer.Start();
        var pipeline = new GpsPipelineService(
            gps, toolPosition, new TrackGuidanceService(),
            new SectionControlService(toolPosition, coverage, config), coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    Substitute.For<AgOpenWeb.Services.Geometry.IPolygonOffsetService>(), config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
                NullLogger<YouTurnStateMachine>.Instance, config),
            Substitute.For<IAudioService>(),
            new PipelineIntents(),
            new GpsHeadingFusionService(config),
            NullLogger<GpsPipelineService>.Instance,
            config,
            new PositionEstimator());
        pipeline.SetLocalPlane(new LocalPlane(new Wgs84(lat0, lon0), new SharedFieldProperties()));
        pipeline.SynchronousMode = true;
        pipeline.Start();
        var results = new List<GpsCycleResult>();
        pipeline.CycleCompleted += r => results.Add(r);
        try
        {
            pipeline.SetAutoSteerEngaged(true);
            autoSteer.Engage();
            void Fix(double north) => gps.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                {
                    Latitude = lat0 + north / mPerDegLat, Longitude = lon0, Heading = 0, Speed = 1.0,
                },
                FixQuality = 4,
                HasDualHeading = true,
                IsValid = true,
            });
            for (double n = 0; n <= 10; n += 0.25) Fix(n);
            Assert.That(autoSteer.RecentSteerPause, Is.EqualTo(SteerPause.None), "forward: steering");
            Assert.That(SteerStatusSent(udp, autoSteer), Is.EqualTo(1), "forward: the module is asked to steer");

            for (double n = 9.75; n >= 7; n -= 0.25) Fix(n);

            Assert.That(results[^1].IsReverse, Is.True);
            Assert.That(results[^1].AutoSteerDisengagedThisCycle, Is.False);
            Assert.That(autoSteer.RecentSteerPause, Is.EqualTo(expected));
            // The pause is what the module is told, not only what the app remembers.
            Assert.That(SteerStatusSent(udp, autoSteer), Is.EqualTo(steerInReverse ? 1 : 0),
                "PGN 254's status while reversing");
        }
        finally
        {
            pipeline.Stop();
            autoSteer.Stop();
            gps.Stop();
        }
    }
}
