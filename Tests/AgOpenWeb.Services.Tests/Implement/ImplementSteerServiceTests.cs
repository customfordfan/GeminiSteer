// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Implement;

/// <summary>
/// Host-loop facade tests for Claudesteer's UI seam backed by GeminiSteer's
/// <see cref="IPassiveImplementSteerService"/>: switch refusals, AutoSteer safety
/// interlocks, Implement GPS coupling, stop reports, and ResetLearning delegation.
/// </summary>
[TestFixture]
public class ImplementSteerServiceTests
{
    private ConfigurationStore _store = null!;
    private IGpsPipelineService _pipeline = null!;
    private IPassiveImplementSteerService _passive = null!;
    private TimerFactory _timers = null!;
    private ImplementSteerService _service = null!;
    private List<string> _told = null!;

    private sealed class TimerFactory : IUiTimerFactory
    {
        public ManualUiTimer? Last;
        public IUiTimer Create() => Last = new ManualUiTimer();
    }

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        _store.Vehicle.Wheelbase = 2.7;
        _store.Vehicle.HitchLength = 1.5;
        _store.Vehicle.MaxSteerAngle = 35;
        _store.Tool.IsToolTrailing = true;
        _store.Tool.IsToolRearFixed = false;
        _store.Tool.IsToolFrontFixed = false;
        _store.Tool.IsToolTBT = false;
        _store.Tool.TrailingHitchLength = 4;
        _store.Connections.ImplementGpsEnabled = true;
        _store.Connections.ImplementGpsAntennaBehindHitch = 3;
        _store.ActiveVehicleProfileName = "Puma";
        _store.ActiveToolProfileName = "Drill 3m";
        _pipeline = Substitute.For<IGpsPipelineService>();
        _passive = Substitute.For<IPassiveImplementSteerService>();
        _timers = new TimerFactory();
        _service = new ImplementSteerService(_store, new InlineUiDispatcher(), _timers, _pipeline, passiveSteer: _passive);
        _told = new List<string>();
        _service.Notice += _told.Add;
    }

    private void GoodFix() => _service.Link.SawTractorFix(roll: true, rtk: true);

    [Test]
    public void It_is_off_by_default_and_switches_on_with_a_good_fix()
    {
        Assert.That(new ConnectionConfig().ImplementSteerEnabled, Is.False, "off by default");
        GoodFix();
        Assert.That(_service.Set(true), Is.Null);
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.True);
        Assert.That(_service.Link.Settings.On, Is.True);
        Assert.That(_service.Link.Settings.WhyNot, Is.Null);
        Assert.That(_service.Link.Settings.Pair, Is.EqualTo("Puma+Drill 3m"));
    }

    [Test]
    public void It_is_refused_without_a_tractor_fix()
    {
        Assert.That(_service.Set(true), Does.Contain("No GPS fix"));
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
        Assert.That(_told, Has.Count.EqualTo(1));
    }

    [Test]
    public void It_is_refused_without_the_tractors_roll()
    {
        _service.Link.SawTractorFix(roll: false, rtk: true);
        Assert.That(_service.Set(true), Does.Contain("no roll"));
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
    }

    [Test]
    public void It_is_refused_without_RTK()
    {
        _service.Link.SawTractorFix(roll: true, rtk: false);
        Assert.That(_service.Set(true), Does.Contain("RTK"));
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
    }

    [Test]
    public void It_is_refused_with_Stanley_and_without_the_measures()
    {
        GoodFix();
        _store.Guidance.IsPurePursuit = false;
        Assert.That(_service.Set(true), Does.Contain("Pure Pursuit"));
        _store.Guidance.IsPurePursuit = true;
        _store.Connections.ImplementGpsAntennaBehindHitch = 0;
        Assert.That(_service.Set(true), Does.Contain("antenna"));
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
    }

    [Test]
    public void Neither_way_is_taken_with_AutoSteer_on()
    {
        GoodFix();
        _pipeline.IsAutoSteerEngaged.Returns(true);
        Assert.That(_service.Set(true), Does.Contain("AutoSteer off first"));
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
        _pipeline.IsAutoSteerEngaged.Returns(false);
        Assert.That(_service.Set(true), Is.Null);
        _pipeline.IsAutoSteerEngaged.Returns(true);
        Assert.That(_service.Set(false), Does.Contain("AutoSteer off first"));
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.True, "the line steered never changes under the tractor");
    }

    [Test]
    public void Switching_Implement_GPS_off_unticks_the_steering_and_tells_nothing()
    {
        GoodFix();
        Assert.That(_service.Set(true), Is.Null);
        _told.Clear();
        _store.Connections.ImplementGpsEnabled = false;
        _service.Tick();
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
        Assert.That(_service.Link.Settings.On, Is.False);
        Assert.That(_told, Is.Empty, "no warning");
        _store.Connections.ImplementGpsEnabled = true;
        _service.Tick();
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
    }

    [Test]
    public void Switching_Implement_GPS_off_with_AutoSteer_on_waits_for_AutoSteer_to_go_off()
    {
        GoodFix();
        Assert.That(_service.Set(true), Is.Null);
        _pipeline.IsAutoSteerEngaged.Returns(true);
        _store.Connections.ImplementGpsEnabled = false;
        _service.Tick();
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.True, "never changed under the tractor");
        _pipeline.IsAutoSteerEngaged.Returns(false);
        _service.Tick();
        Assert.That(_store.Connections.ImplementSteerEnabled, Is.False);
    }

    [Test]
    public void A_setting_missing_is_said_to_the_cycle()
    {
        _store.Connections.ImplementGpsEnabled = false;
        _service.Start();
        Assert.That(_service.Link.Settings.WhyNot, Does.Contain("Implement GPS is off"));
        _passive.Received(1).Start();
    }

    [Test]
    public void A_measure_changed_updates_the_settings_stamp()
    {
        _service.Start();
        var before = _service.Link.Settings;
        _store.Tool.TrailingHitchLength = 5;
        _timers.Last!.Fire();
        Assert.That(_service.Link.Settings, Is.Not.SameAs(before));
        Assert.That(_service.Link.Settings.Stamp, Is.Not.EqualTo(before.Stamp));
    }

    [Test]
    public void A_stop_is_told_once()
    {
        GoodFix();
        _service.Set(true);
        _told.Clear();
        _service.Link.ReportStop(new ImplementSteerStopReport("Implement GPS lost", "[Implement steer] stop"));
        _service.Tick();
        _service.Tick();
        Assert.That(_told, Is.EqualTo(new[] { "Implement GPS lost" }));
    }

    [Test]
    public void Reset_delegates_to_passive_steer_and_increments_resets()
    {
        GoodFix();
        _service.Start();
        Assert.That(_service.Set(true), Is.Null);
        int before = _service.Link.Resets;

        Assert.That(_service.ResetLearning(), Is.Null);
        _passive.Received(1).ResetLearnedModel();
        Assert.That(_service.Link.Resets, Is.EqualTo(before + 1));
    }

    [Test]
    public void Reset_is_refused_with_AutoSteer_on_or_when_switched_off()
    {
        Assert.That(_service.ResetLearning(), Does.Contain("not switched on"));
        Assert.That(_service.Link.Resets, Is.EqualTo(0));
        _passive.DidNotReceive().ResetLearnedModel();

        GoodFix();
        _service.Set(true);
        _told.Clear();
        _pipeline.IsAutoSteerEngaged.Returns(true);
        Assert.That(_service.ResetLearning(), Does.Contain("AutoSteer off first"));
        Assert.That(_service.Link.Resets, Is.EqualTo(0));
        _passive.DidNotReceive().ResetLearnedModel();
        Assert.That(_told, Has.Count.EqualTo(1));
    }

    [Test]
    public void Stop_stops_the_passive_steer_service_once()
    {
        _service.Start();
        _service.Stop();
        _service.Stop();
        _passive.Received(1).Stop();
    }
}
