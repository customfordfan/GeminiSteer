// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Tool › Tram › Highlight tram passes (fork only): the lines the GPS cycle makes (<c>GuidanceSnapshot.TramPasses</c>)
/// reach the Scene through the provider the wiring gives the web server (<c>RemoteServerWiring.Wire</c>), not mirrored
/// through the view model (a new feature adds nothing to it). On the backend the heads build, with a real GPS cycle.
/// The Scene's part is <c>TramPassFrameTests</c> (RemoteServer), the cycle's <c>TramPassHighlightTests</c> (Services).
/// </summary>
[TestFixture, NonParallelizable] // the backend's state lease sets the statics (ConfigurationStore.Instance)
public class TramPassesWiringTests
{
    private string _dataRoot = null!;
    private string? _dataRootBefore;
    private ServiceProvider _sp = null!;
    private IUiDispatcher _host = null!;
    private RemoteServerHost _server = null!;

    private const double LonPerMetre = 1.0 / (111_320.0 * 0.72286); // at 43.7128° N

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-trampasses-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot); // not the developer's own settings

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBackendServices();
        // What each head registers of its own.
        services.AddSingleton<ILocalNetworkInfoProvider, SystemLocalNetworkInfoProvider>();
        services.AddSingleton<AgOpenWeb.Services.Network.INetworkWatcher, AgOpenWeb.Services.Network.NetworkWatcher>();
        services.AddSingleton<IBatteryService, AgOpenWeb.Services.Battery.NullBatteryService>();
        _sp = services.BuildServiceProvider();
        _sp.GetRequiredService<ISettingsService>().Load();
        _sp.GetRequiredService<IConfigurationService>().LoadAppSettings();
        _sp.GetRequiredService<IPersistentStateService>().Load();
        WebBackend.WireCrossServices(_sp);

        _host = _sp.GetRequiredService<IUiDispatcher>();
        _server = new RemoteServerHost();
        OnHost(() => RemoteServerWiring.Wire(_server, _sp.GetRequiredService<MainViewModel>(), _sp,
            _sp.GetRequiredService<IConfigurationService>(), Substitute.For<IBoundaryImageryCapture>()));
    }

    [TearDown]
    public void TearDown()
    {
        (_sp.GetRequiredService<IGpsPipelineService>()).Stop();
        BugReportRemote.Stop();
        AgShareRemote.Ui = null;
        _sp.Dispose();
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private void OnHost(Action a) => Assert.That(_host.InvokeAsync(a).Wait(TimeSpan.FromSeconds(10)), Is.True, "the host loop answers");

    // What the wiring gave the web server for the Scene: kept until the server's broadcaster is made, which it is not here
    // (the server is not started, its port stays shut).
    private Func<TramPassLines?>? Provider() => (Func<TramPassLines?>?)typeof(RemoteServerHost)
        .GetField("_tramPassesProvider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(_server);

    [Test]
    public void The_lines_the_GPS_cycle_makes_reach_the_scene_through_the_wiring()
    {
        var config = _sp.GetRequiredService<ConfigurationStore>();
        config.Vehicle.AntennaPivot = 0;
        config.Vehicle.AntennaOffset = 0;
        config.Tool.Width = 3;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 300);
        config.Tool.Offset = 0;
        config.Tool.Overlap = 0;
        config.Tram.TramWidth = 24; // a 3 m drill and a 24 m sprayer: every 8th pass
        config.Tram.HighlightPasses = true;
        config.Tram.HighlightFirstPass = 1;

        var provider = Provider();
        Assert.That(provider, Is.Not.Null, "the wiring gives the server the tram passes");
        Assert.That(provider!(), Is.Null, "none before a cycle");

        var pipeline = (GpsPipelineService)_sp.GetRequiredService<IGpsPipelineService>();
        pipeline.SetLocalPlane(new LocalPlane(new Wgs84(43.7128, -74.006), new SharedFieldProperties()));
        pipeline.SynchronousMode = true;
        pipeline.Start();
        pipeline.SetActiveTrack(new Models.Track.Track
        {
            Name = "AB",
            Points = new List<Vec3> { new(0, -100, 0), new(0, 100, 0) },
            Type = Models.Track.TrackType.ABLine,
        }, passNumber: 8, nudgeOffset: 0); // 9R, a tram pass
        pipeline.SetAutoSteerEngaged(true);
        var gps = _sp.GetRequiredService<IGpsService>();
        for (int i = 0; i < 3; i++)
            gps.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                    { Latitude = 43.7128, Longitude = -74.006 + 25.5 * LonPerMetre, Heading = 0, Speed = 3 },
                FixQuality = 4,
                IsValid = true,
            });

        var tram = provider();
        Assert.That(tram, Is.Not.Null, "the last cycle's lines");
        Assert.Multiple(() =>
        {
            Assert.That(tram!.OnPassShown, Is.True, "9R is a tram pass");
            Assert.That(tram.Every, Is.EqualTo(8));
            Assert.That(tram.Lines.Select(l => Math.Round(l.Average(p => p.Easting), 1)),
                Is.EqualTo(new[] { -46.5, -22.5, 1.5, 49.5, 73.5, 97.5 }), "16L, 8L, 1R, 17R, 25R, 33R: 9R is drawn by its own line");
        });

        pipeline.SetActiveTrack(null, passNumber: 0, nudgeOffset: 0); // guidance stopped
        gps.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position
                { Latitude = 43.7128, Longitude = -74.006 + 25.5 * LonPerMetre, Heading = 0, Speed = 3 },
            FixQuality = 4,
            IsValid = true,
        });
        Assert.That(provider(), Is.Null, "a cycle with no line has none");
    }
}
