// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The left / right values (AutoSteer › Gain: Slow the Faster Side and each side's Minimum To Move; fork only)
/// are in the Config frame, sent again when its fingerprint changes. They were added to a weighted sum, so a
/// change of the two together by amounts that cancel (+73 and -71) left the fingerprint as it was and the
/// screens showed the old values (Sourcery on fork #407).
/// </summary>
[TestFixture]
public class SteerSidesConfigFrameTests
{
    private static (SceneProjector Projector, ConfigurationStore Config) Make()
    {
        var config = new ConfigurationStore();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var projector = new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), Substitute.For<IAutoSteerService>(),
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist);
        return (projector, config);
    }

    [Test]
    public void Every_change_of_the_two_values_together_sends_the_config_frame_again()
    {
        var (p, config) = Make();
        var a = config.AutoSteer;
        var seen = new HashSet<long>();
        for (int balance = -AutoSteerConfig.SideLimit; balance <= AutoSteerConfig.SideLimit; balance++)
            for (int extra = -AutoSteerConfig.SideLimit; extra <= AutoSteerConfig.SideLimit; extra++)
            {
                a.SideBalance = balance;
                a.SideMinExtra = extra;
                Assert.That(seen.Add(p.ConfigFingerprint()), Is.True, $"balance {balance}, extra {extra}: a fingerprint seen before");
            }
    }

    [Test]
    public void The_change_that_cancelled_out_is_seen()
    {
        var (p, config) = Make();
        config.AutoSteer.SideBalance = -23;
        config.AutoSteer.SideMinExtra = 35;
        long before = p.ConfigFingerprint();
        config.AutoSteer.SideBalance = 50;    // +73
        config.AutoSteer.SideMinExtra = -36;  // -71
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before));
    }
}
