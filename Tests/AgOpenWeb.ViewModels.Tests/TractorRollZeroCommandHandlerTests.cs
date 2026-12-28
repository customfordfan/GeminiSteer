// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The roll's commands from a screen through the command handler the wiring registers on the web server
/// (<c>RemoteServerWiring.Wire</c>), on the backend the heads build (<see cref="BackendServices.AddBackendServices"/>):
/// the handler the hub hands each command a screen sends, with the ids and arguments the page sends, posted to the host
/// loop as a screen's are. Sourcery on fork #674: the other tests go in by <c>ApplyRollCommand</c>, so a handler that no
/// longer sent the page's commands there passed them all (a test that read its lines did not hold either). Nothing is
/// started but the tractor's roll zero by turning round (the web server's port, the UDP port and the view model's loops
/// stay shut). Fork only.
/// </summary>
[TestFixture, NonParallelizable] // the backend's state lease sets the statics (ConfigurationStore.Instance)
public class TractorRollZeroCommandHandlerTests
{
    private string _dataRoot = null!;
    private string? _dataRootBefore;
    private ServiceProvider _sp = null!;
    private IUiDispatcher _host = null!;
    private TractorRollTurnZeroService _turn = null!;
    private Action<string, string> _handler = null!;
    private readonly List<string> _lines = new();

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-rollcmd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot); // not the developer's own settings

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new ListProvider(_lines)).SetMinimumLevel(LogLevel.Information));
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
        var server = new RemoteServerHost();
        OnHost(() =>
        {
            var vm = _sp.GetRequiredService<MainViewModel>();
            _turn = _sp.GetRequiredService<TractorRollTurnZeroService>();
            _turn.Start();
            RemoteServerWiring.Wire(server, vm, _sp, _sp.GetRequiredService<IConfigurationService>(),
                Substitute.For<IBoundaryImageryCapture>());
        });
        // What the hub is given at the server's start (RemoteServerHost.StartAsync: _ws.CommandHandler = _commandHandler),
        // read here as the server is not started (its port stays shut).
        _handler = (Action<string, string>)typeof(RemoteServerHost)
            .GetField("_commandHandler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;
    }

    [TearDown]
    public void TearDown()
    {
        _turn?.Stop(TimeSpan.FromSeconds(2));
        BugReportRemote.Stop();
        AgShareRemote.Ui = null;
        _sp.Dispose();
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private void OnHost(Action a) => Assert.That(_host.InvokeAsync(a).Wait(TimeSpan.FromSeconds(10)), Is.True, "the host loop answers");

    // A command as a screen's: handed to the wiring's handler (the hub's thread), which posts it to the host loop; then
    // the host loop's next turn, so what the command did is done.
    private void Send(string cmd, string arg = "")
    {
        _handler(cmd, arg);
        OnHost(() => { });
    }

    private string[] Toasts() { lock (_lines) return _lines.Where(l => l.Contains("Toast: ")).ToArray(); }

    [Test]
    public void Zero_Roll_from_a_screen_reaches_the_service_through_the_handler_the_wiring_registers()
    {
        var store = _sp.GetRequiredService<ConfigurationStore>();
        double before = 0;
        OnHost(() => before = store.Ahrs.RollZero);
        // the tractor's GPS heard, its roll sent as 0.5° (as the parser hands each fix to the GPS service)
        var gps = _sp.GetRequiredService<IGpsService>();
        for (int i = 0; i < 5; i++)
            gps.UpdateGpsData(new AgOpenWeb.Models.GpsData { RollRead = true, RollSent = 0.5, ImuRoll = 0.5 - before });

        Send("roll.zeroCalibrate");   // Tools › Roll Correction's Zero Roll, Vehicle › Roll's Zero Now

        CalibrationRecord? rec = null;
        double after = 0;
        OnHost(() => { after = store.Ahrs.RollZero; rec = store.Calibrations.Latest(CalibrationKinds.RollZero); });
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.EqualTo(0.5).Within(1e-9), "the roll as sent read as level");
            Assert.That(rec, Is.Not.Null, "its calibration record");
            Assert.That(rec!.Values["rollReadDeg"], Is.EqualTo(0.5 - before).Within(1e-9));
            Assert.That(rec.Values["readings"], Is.EqualTo(5));
        });
    }

    [Test]
    public void The_card_s_commands_from_a_screen_start_and_cancel_a_run_and_what_it_says_is_a_toast()
    {
        Send("roll.turnRound", "watch");   // the card open on the screen in control
        Send("roll.turnRound", "start");

        TractorRollTurnView view = null!;
        bool underWay = false;
        OnHost(() => { view = _turn.View; underWay = _turn.UnderWay; });
        Assert.Multiple(() =>
        {
            Assert.That(underWay, Is.True, "started");
            Assert.That(view.Place, Is.EqualTo(TractorRollTurnPlace.RollCard), "on the card");
            Assert.That(Toasts(), Has.Some.Contains("Toast: Measuring the first way"), "what it says goes to the screens");
        });

        Send("roll.turnRound", "cancel");
        OnHost(() => underWay = _turn.UnderWay);
        Assert.That(underWay, Is.False, "cancelled");
    }

    private sealed class ListProvider(List<string> into) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(categoryName, into);
        public void Dispose() { }
    }

    private sealed class ListLogger(string category, List<string> into) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (into) into.Add(category + ": " + formatter(state, exception));
        }
    }
}
