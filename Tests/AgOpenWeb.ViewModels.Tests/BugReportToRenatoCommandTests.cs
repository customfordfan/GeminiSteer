// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Net.WebSockets;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Extras;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Fork only: a screen's Send Report goes to Renato's version's own service (<c>app.bugReport.sendFork</c>), with
/// Fork Extras › <i>Bug report</i> on or off, and never to the official maintainers' service, which takes reports only
/// from builds of the official repository (Chris, 17 Dec 2026): <c>app.bugReport.send</c> (a page from before, which
/// offered them) is refused and nothing is queued. The commands go in by the handler the wiring registers on the web
/// server (<c>RemoteServerWiring.Wire</c>), on the backend the heads build, as a screen's do. Renato's service is
/// pointed at a port where nothing listens (<c>AGOPENWEB_FORK_BUGREPORT_URL</c>): a test never sends a report to it.
/// A screen without control makes and sends none: its commands go through the web server's hub with the rule the
/// wiring gives the server.
/// The page is <c>BugReportPanelPageTests</c> (RemoteServer), the outbox's refusal <c>OfficialReportRefusalTests</c>.
/// </summary>
[TestFixture, NonParallelizable] // the backend's state lease sets the statics (ConfigurationStore.Instance), BugReportRemote
public class BugReportToRenatoCommandTests
{
    private const string NowhereUrl = "http://127.0.0.1:9/v1/reports"; // the discard port: refused at once
    private string _dataRoot = null!;
    private string? _dataRootBefore, _forkUrlBefore;
    private ServiceProvider _sp = null!;
    private IUiDispatcher _host = null!;
    private Action<string, string> _handler = null!;
    private RemoteServerHost _server = null!;

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _forkUrlBefore = Environment.GetEnvironmentVariable("AGOPENWEB_FORK_BUGREPORT_URL");
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-report-renato-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot); // not the developer's own settings or reports
        Environment.SetEnvironmentVariable("AGOPENWEB_FORK_BUGREPORT_URL", NowhereUrl);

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

        var server = _server = new RemoteServerHost();
        OnHost(() => RemoteServerWiring.Wire(server, _sp.GetRequiredService<MainViewModel>(), _sp,
            _sp.GetRequiredService<IConfigurationService>(), Substitute.For<IBoundaryImageryCapture>()));
        // What the hub is given at the server's start (RemoteServerHost.StartAsync), read here as the server is not
        // started (its port stays shut).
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
        Environment.SetEnvironmentVariable("AGOPENWEB_FORK_BUGREPORT_URL", _forkUrlBefore);
        try { Directory.Delete(_dataRoot, true); } catch { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private void OnHost(Action a) => Assert.That(_host.InvokeAsync(a).Wait(TimeSpan.FromSeconds(10)), Is.True, "the host loop answers");

    // A command as a screen's: handed to the wiring's handler, which posts it to the host loop; then the host loop's
    // next turn, so what the command did is done.
    private void Send(string cmd, string arg)
    {
        _handler(cmd, arg);
        OnHost(() => { });
    }

    private string Status()
    {
        string status = "";
        OnHost(() => status = _sp.GetRequiredService<ApplicationState>().BugReportSendStatus);
        return status;
    }

    // A report as Create leaves it in the reports folder (the outbox reads only that folder).
    private string Report()
    {
        Directory.CreateDirectory(BugReportRemote.ReportsDirectory);
        Assert.That(BugReportRemote.ReportsDirectory, Does.StartWith(_dataRoot), "the test's own data folder");
        const string name = "bugreport_test_20261217_120000.zip";
        using (var z = ZipFile.Open(Path.Combine(BugReportRemote.ReportsDirectory, name), ZipArchiveMode.Create))
        using (var w = new StreamWriter(z.CreateEntry("system_info.txt").Open()))
            w.Write("Build Info: test\n");
        return name;
    }

    private string[] Queued()
    {
        var dir = Path.Combine(BugReportRemote.ReportsDirectory, "outbox");
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Select(File.ReadAllText).ToArray() : [];
    }

    [TestCase(true, TestName = "Send_Report_goes_to_Renatos_service_with_the_bug_report_extra_on")]
    [TestCase(false, TestName = "Send_Report_goes_to_Renatos_service_with_the_bug_report_extra_off")]
    public void Send_Report_goes_to_Renatos_service(bool extraOn)
    {
        if (!extraOn) Send("extras.set", "bugReport|0");
        var extras = _sp.GetRequiredService<ForkExtrasService>();
        Assert.That(extras.IsOn(ForkExtra.BugReport), Is.EqualTo(extraOn), "the extra as the test wants it");
        var zip = Report();

        Send("app.bugReport.sendFork", zip + "\trenatorgr\t\t\t"); // as the page sends it, no title or description

        Assert.Multiple(() =>
        {
            Assert.That(Status(), Is.AnyOf("sending", "queued"), "taken, not refused");
            var queued = Queued();
            Assert.That(queued, Has.Length.EqualTo(1));
            Assert.That(queued.FirstOrDefault(), Does.Contain(NowhereUrl), "to Renato's service, kept for a retry too");
        });
    }

    [Test]
    public void The_official_maintainers_send_from_a_page_from_before_is_refused_and_nothing_is_queued()
    {
        var zip = Report();

        Send("app.bugReport.send", zip + "\trenatorgr\t\tA title long enough for it\tA description long enough for the official service.");

        Assert.Multiple(() =>
        {
            Assert.That(Status(), Is.EqualTo("rejected|" + BugReportRemote.NotForOfficial));
            Assert.That(Queued(), Is.Empty, "sent nowhere");
        });
    }

    [Test]
    public void A_tab_of_an_older_page_refused_after_the_report_was_sent_leaves_it_as_sent()
    {   // One screen's Send Report took the report; a tab of a page from before (which offered the official
        // maintainers) then asks to send it there: the panel keeps saying it is on its way (Sourcery on fork #693).
        var zip = Report();
        Send("app.bugReport.sendFork", zip + "\trenatorgr\t\t\t");
        Assert.That(Status(), Is.AnyOf("sending", "queued"));

        Send("app.bugReport.send", zip + "\trenatorgr\t\tA title long enough for it\tA description long enough for the official service.");

        Assert.Multiple(() =>
        {
            Assert.That(Status(), Is.AnyOf("sending", "queued"), "not told as rejected");
            Assert.That(Queued(), Has.Length.EqualTo(1), "still queued for Renato's service, once");
        });
    }

    [Test]
    public void A_tab_of_an_older_page_naming_a_report_the_panel_no_longer_shows_leaves_the_panels_alone()
    {   // The panel shows another report (made since); a tab of a page from before asks to send the last one to the
        // official maintainers: refused, and the report shown is not told as rejected (Sourcery on fork #693).
        var older = Report();
        var shown = Path.Combine(BugReportRemote.ReportsDirectory, "bugreport_test_20261217_120500.zip");
        File.Copy(Path.Combine(BugReportRemote.ReportsDirectory, older), shown);
        OnHost(() => BugReportRemote.NewReport(shown));

        Send("app.bugReport.send", older + "\trenatorgr\t\tA title long enough for it\tA description long enough for the official service.");

        Assert.Multiple(() =>
        {
            Assert.That(Status(), Is.Empty, "the report shown has no send to tell of");
            Assert.That(Queued(), Is.Empty, "sent nowhere");
        });
    }

    [Test]
    public async Task A_screen_without_control_makes_and_sends_no_report()
    {   // The rule the wiring gives the web server (what its hub is given at the start), on a hub with one screen in
        // control and one that only looks (Sourcery on fork #693: a list of the ids alone held nothing of the server).
        var restricted = (Func<string, bool>?)typeof(RemoteServerHost)
            .GetField("_isRestricted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(_server);
        Assert.That(restricted, Is.Not.Null, "the wiring gives the server its rule");
        var zip = Report();
        var commands = new[]
        {
            "app.bugReport|Hand test 218\tA description\t1\t1",
            "app.bugReport.sendFork|" + zip + "\trenatorgr\t\t\t",
            "app.bugReport.send|" + zip + "\trenatorgr\t\tA title long enough for it\tA description long enough.",
        };
        var ran = new List<string>();
        var refused = new List<string>();
        var authority = new ControlAuthority();
        var inControl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        authority.Changed += s => { if (s.Held) inControl.TrySetResult(); };
        var hub = new WebSocketHub(authority)
        {
            IsRestrictedCommand = restricted,
            CommandHandler = (id, arg) => { lock (ran) ran.Add(id); _handler(id, arg); },
            CommandRefused = (_, id, _) => { lock (refused) refused.Add(id); },
        };

        var tablet = new HeldSocket(); // the screen in control: the first one, never gives it up
        var tabletTask = hub.HandleAsync(tablet, CancellationToken.None);
        // Waited for by the control it is given, not a count polled for a while (Sourcery on fork #693: a slow runner
        // could run past the poll).
        await inControl.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That(hub.ClientCount, Is.EqualTo(1));
        await hub.HandleAsync(new ScriptedSocket(commands), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        OnHost(() => { });

        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.Empty, "nothing ran for the screen that only looks");
            Assert.That(refused, Is.EqualTo(new[] { "app.bugReport", "app.bugReport.sendFork", "app.bugReport.send" }));
            Assert.That(Queued(), Is.Empty, "nothing queued");
            Assert.That(Status(), Is.Empty, "the panel's send state untouched");
            Assert.That(Directory.GetFiles(BugReportRemote.ReportsDirectory, "*.zip"), Is.EqualTo(new[]
                { Path.Combine(BugReportRemote.ReportsDirectory, zip) }), "no report made");
        });
        tablet.Leave();
        await tabletTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // A screen that stays connected until it leaves, and says nothing.
    private sealed class HeldSocket : WebSocket
    {
        private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;
        public void Leave() => _left.TrySetResult();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() { _state = WebSocketState.Aborted; _left.TrySetResult(); }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool e, CancellationToken ct) => Task.CompletedTask;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            await _left.Task.WaitAsync(ct);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }
    }

    // A screen that sends its commands, each a text message of its own, then closes.
    private sealed class ScriptedSocket(string[] commands) : WebSocket
    {
        private int _next;
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool e, CancellationToken ct) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (_next >= commands.Length) return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            var bytes = System.Text.Encoding.UTF8.GetBytes(commands[_next++]);
            Assert.That(bytes.Length, Is.LessThanOrEqualTo(buffer.Count), "one read holds the command");
            Array.Copy(bytes, 0, buffer.Array!, buffer.Offset, bytes.Length);
            return Task.FromResult(new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true));
        }
    }
}
