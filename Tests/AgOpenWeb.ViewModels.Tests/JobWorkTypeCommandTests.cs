// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Fields;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Fields and Jobs' <i>Set on Job</i> from a screen (fork only): a job started without a work type, or with the wrong
/// one, had no way to get another (a tester, 16 Dec 2026). The page sends <c>field.setWorkType|field \t job \t type</c>;
/// the command goes in by the handler the wiring registers on the web server (<c>RemoteServerWiring.Wire</c>), on the
/// backend the heads build, posted to the host loop as a screen's are, to the job service; what it did is a toast. The
/// job service itself is <c>JobServiceTests</c> (Services), the page <c>JobWorkTypeLaterPageTests</c> (RemoteServer).
/// </summary>
[TestFixture, NonParallelizable] // the backend's state lease sets the statics (ConfigurationStore.Instance)
public class JobWorkTypeCommandTests
{
    private string _dataRoot = null!;
    private string? _dataRootBefore;
    private ServiceProvider _sp = null!;
    private IUiDispatcher _host = null!;
    private IJobService _jobs = null!;
    private string _fields = null!;
    private Action<string, string> _handler = null!;
    private readonly List<string> _lines = new();

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-worktype-" + Guid.NewGuid().ToString("N"));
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
        _jobs = _sp.GetRequiredService<IJobService>();
        _fields = _sp.GetRequiredService<ISettingsService>().Settings.FieldsDirectory;
        Assert.That(_fields, Does.StartWith(_dataRoot), "the test's own data folder");
        Directory.CreateDirectory(Path.Combine(_fields, "Tapada"));

        var server = new RemoteServerHost();
        OnHost(() => RemoteServerWiring.Wire(server, _sp.GetRequiredService<MainViewModel>(), _sp,
            _sp.GetRequiredService<IConfigurationService>(), Substitute.For<IBoundaryImageryCapture>()));
        // What the hub is given at the server's start (RemoteServerHost.StartAsync: _ws.CommandHandler = _commandHandler),
        // read here as the server is not started (its port stays shut).
        _handler = (Action<string, string>)typeof(RemoteServerHost)
            .GetField("_commandHandler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;
    }

    [TearDown]
    public void TearDown()
    {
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
    private void Send(string cmd, string arg)
    {
        _handler(cmd, arg);
        OnHost(() => { });
    }

    private string[] Toasts() { lock (_lines) return _lines.Where(l => l.Contains("Toast: ")).ToArray(); }

    private string FieldDir => Path.Combine(_fields, "Tapada");

    [Test]
    public void Set_on_Job_from_a_screen_gives_a_job_started_without_one_its_work_type()
    {
        OnHost(() => { _jobs.CreateJob("Tapada", "", "", "2026-12-16"); _jobs.SuspendCurrentJob(); });

        Send("field.setWorkType", "Tapada\t2026-12-16\tseeding"); // as the page sends it

        Assert.Multiple(() =>
        {
            Assert.That(JobJsonService.Load(FieldDir, "2026-12-16")!.WorkType, Is.EqualTo("seeding"));
            Assert.That(Toasts(), Has.Some.EndsWith("Toast: 2026-12-16: work type seeding"), "the screen is told");
        });
    }

    [Test]
    public void Set_on_Job_from_a_screen_reaches_the_open_job()
    {
        OnHost(() => _jobs.CreateJob("Tapada", "", "", "2026-12-16"));

        Send("field.setWorkType", "Tapada\t2026-12-16\tseeding");

        string? open = null;
        OnHost(() => open = _jobs.ActiveJob?.WorkType);
        Assert.That(open, Is.EqualTo("seeding"), "the open job in memory, which its next save writes");
    }

    [TestCase("Tapada\t2026-12-16\t", "Toast: Type or pick a work type first", TestName = "Set_on_Job_with_no_work_type_says_so")]
    [TestCase("Tapada\t2026-12-01\tseeding", "Toast: The work type of 2026-12-01 could not be changed", TestName = "Set_on_Job_for_a_job_not_there_says_so")]
    public void Set_on_Job_refused_says_why_and_changes_nothing(string arg, string toast)
    {
        OnHost(() => { _jobs.CreateJob("Tapada", "spraying", "", "2026-12-16"); _jobs.SuspendCurrentJob(); });

        Send("field.setWorkType", arg);

        Assert.Multiple(() =>
        {
            Assert.That(Toasts(), Has.Some.EndsWith(toast));
            Assert.That(JobJsonService.Load(FieldDir, "2026-12-16")!.WorkType, Is.EqualTo("spraying"), "unchanged");
        });
    }

    // A job.json that cannot be read is said, with why, not thrown on the host loop; the whole exception goes to the
    // host's log (Sourcery on fork #687).
    [Test]
    public void Set_on_Job_for_a_job_file_that_cannot_be_read_says_so_and_why()
    {
        OnHost(() => { _jobs.CreateJob("Tapada", "", "", "2026-12-16"); _jobs.SuspendCurrentJob(); });
        File.WriteAllText(Path.Combine(FieldDir, "jobs", "2026-12-16", "job.json"), "{ not json");

        var said = RemoteServerWiring.ApplyJobWorkType(_jobs, "Tapada\t2026-12-16\tseeding");
        Assert.That(said, Does.StartWith("The work type of 2026-12-16 could not be changed: "));
        Assert.That(said.Length, Is.GreaterThan("The work type of 2026-12-16 could not be changed: ".Length), "the cause");
    }

    // A tab pasted into the Work Type box is not where the type is cut off (the tab parts the command's fields): the
    // rest is kept, as a space (Sourcery on fork #687).
    [Test]
    public void Set_on_Job_keeps_a_work_type_with_a_tab_whole()
    {
        OnHost(() => { _jobs.CreateJob("Tapada", "", "", "2026-12-16"); _jobs.SuspendCurrentJob(); });

        Send("field.setWorkType", "Tapada\t2026-12-16\tno-till\tseeding");

        Assert.Multiple(() =>
        {
            Assert.That(JobJsonService.Load(FieldDir, "2026-12-16")!.WorkType, Is.EqualTo("no-till seeding"));
            Assert.That(Toasts(), Has.Some.EndsWith("Toast: 2026-12-16: work type no-till seeding"));
        });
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
