// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Send Report in the Bug Report panel: queues the dump in the BugReportOutbox and keeps the
// outbox moving, at start (reports left from last time) and on every network check (the
// NetworkWatcher's heartbeat, and at once when the network comes back). The panel
// shows the latest report's state from ApplicationState.BugReportSendStatus, a code the
// client words: "sending", "queued", "sent|<issue>|<url>", "accepted", "rejected|<message>".

using System;
using System.IO;
using System.Threading.Tasks;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.BugReport;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Network;

namespace AgOpenWeb.RemoteWiring;

internal static class BugReportRemote
{
    private static BugReportOutbox? _outbox;
    private static ApplicationState? _state;
    private static IUiDispatcher? _ui;
    private static string? _current; // the zip the panel is showing

    internal static string ReportsDirectory => Path.Combine(AppDataRoot.Documents, "BugReports");

    /// <summary>Fork only: told the path of each report the service took, on the outbox's task (the whole day's logs
    /// move on past what it held, <c>DayLogService.MarkSent</c>). Set by the wiring with the backend, let go with it.</summary>
    internal static Action<string>? ReportSent;

    /// <summary>
    /// Fork only: Renato's version's own bug report service (Tools/bugreport-worker, src/fork-reports.js,
    /// deployed to his Cloudflare account by .github/workflows/fork-bugreport-deploy.yml). The panel's
    /// Send Report always sends there (<c>app.bugReport.sendFork</c>): an issue on renatorgr/AgOpenWeb, the dump
    /// kept in a private repository. AGOPENWEB_FORK_BUGREPORT_URL points a test run at a local `wrangler dev`.
    /// </summary>
    internal static Uri ForkEndpoint =>
        Uri.TryCreate(Environment.GetEnvironmentVariable("AGOPENWEB_FORK_BUGREPORT_URL"), UriKind.Absolute, out var u)
            ? u : DefaultForkEndpoint;

    internal static readonly Uri DefaultForkEndpoint = new("https://agopenweb-fork-reports.renatorgr.workers.dev/v1/reports");

    /// <summary>
    /// Fork only: why no report goes to the official maintainers' service (the outbox's own). It takes reports only
    /// from builds of the official repository's own commits (official Tools/bugreport-worker, BUILD_BRANCHES
    /// "develop,main", 403 UNKNOWN_BUILD for any other), and this build is Renato's version: Chris asked for reports
    /// from the official version only (17 Dec 2026), and each one went up whole before it was turned away. The panel
    /// sends to <see cref="ForkEndpoint"/> only; <c>app.bugReport.send</c> (a page from before, which offered the
    /// official maintainers) and a report an earlier build queued for them are refused with this, sent nowhere.
    /// Until then only a report with some of the day's logs was kept from them (Sourcery on fork #645 and #646).
    /// </summary>
    internal const string NotForOfficial =
        "This is Renato's version: the official maintainers take reports only from the official AgOpenWeb. Send Report sends it to Renato.";

    /// <summary>The backend stopped: let go of it. The next backend in this process (Android)
    /// starts the outbox again with its own state.</summary>
    public static void Stop()
    {
        _outbox = null;
        _state = null;
        _ui = null;
        _current = null;
        ReportSent = null;
    }

    /// <summary>Once per backend, from RemoteServerWiring.Wire.</summary>
    public static void Start(ApplicationState state, IUiDispatcher ui, INetworkWatcher? network)
    {
        if (_outbox != null) return;
        _state = state;
        _ui = ui;
        // AGOPENWEB_BUGREPORT_URL points the outbox's own service (the official one's) at a local `wrangler dev`; this
        // version sends nothing there (WhyNotOfficialAt), so a test run of Renato's service uses
        // AGOPENWEB_FORK_BUGREPORT_URL (ForkEndpoint).
        var url = Environment.GetEnvironmentVariable("AGOPENWEB_BUGREPORT_URL");
        // Fork only: asked before every try at the official service, so a report an earlier build queued for it is
        // taken out of the outbox, not sent (NotForOfficial).
        _outbox = new BugReportOutbox(ReportsDirectory,
            endpoint: Uri.TryCreate(url, UriKind.Absolute, out var u) ? u : null,
            whyNotToOwnService: WhyNotOfficialAt);
        network?.Subscribe(NetworkStage.Uploads, reason => Kick(reason == NetworkCheckReason.AddressChanged));
        Kick();
    }

    /// <summary>arg = zip name \t GitHub user \t email \t title \t description. <paramref name="endpoint"/>:
    /// another service than the outbox's (fork only, <see cref="ForkEndpoint"/>).</summary>
    public static void Send(string arg, string language, Uri? endpoint = null)
    {
        if (_outbox == null || _state == null) return;
        var a = arg.Split('\t');
        var zip = a.Length > 0 ? a[0] : "";
        if (endpoint == null)
        {   // fork only: this version's reports go to Renato's version's own service, never the official maintainers'.
            // Told only of the report the panel shows (or with none shown), and only while no send of it is on its way
            // or done: a tab of an older page refused after another screen sent it, or naming a report the panel no
            // longer shows, showed the panel's report as rejected (Sourcery on fork #693).
            if ((_current == null || zip == _current) && !SendUnderWayOrDone(_state.BugReportSendStatus))
                _state.BugReportSendStatus = "rejected|" + NotForOfficial;
            return;
        }
        try
        {   // false: a send of it is on its way and nothing is queued again; the panel still shows it as sending, and
            // that send's result, posted to this loop after this command, tells it how it went (Kick)
            _outbox.Enqueue(zip, new BugReportMeta(
                Title: a.Length > 3 ? a[3] : "",
                Description: a.Length > 4 ? string.Join("\t", a, 4, a.Length - 4) : "",
                GitHub: a.Length > 1 ? a[1].Trim() : "",
                Language: language,
                Email: a.Length > 2 ? a[2].Trim() : ""), endpoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _state.BugReportSendStatus = "rejected|" + ex.Message;
            return;
        }
        _current = zip;
        _state.BugReportSendStatus = "sending";
        Kick();
    }

    /// <summary>The panel's report is on its way or was taken (the codes the panel words, above).</summary>
    internal static bool SendUnderWayOrDone(string? status) =>
        status is "sending" or "queued" or "accepted" || status?.StartsWith("sent|", StringComparison.Ordinal) == true;

    /// <summary>What the outbox asks before each try at the official service, given the report's path (fork only):
    /// always <see cref="NotForOfficial"/>, whatever the report holds.</summary>
    internal static string? WhyNotOfficialAt(string _) => NotForOfficial;

    /// <summary>A new dump replaces the one the panel shows; its send state starts empty.</summary>
    public static void NewReport(string? zipPath)
    {
        _current = zipPath == null ? null : Path.GetFileName(zipPath);
        if (_state != null) _state.BugReportSendStatus = "";
    }

    private static void Kick(bool networkChanged = false)
    {
        var outbox = _outbox;
        if (outbox == null) return;
        // Taken now: a backend stopped while a send is on its way lets go of the hook, and the report it sent must
        // still move the day's logs on past what it held (the same files; MarkSent only moves forward).
        var reportSent = ReportSent;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var (zip, r) in await outbox.SendDueAsync(networkChanged: networkChanged).ConfigureAwait(false))
                {
                    if (r.Outcome == BugReportOutcome.Sent && (ReportSent ?? reportSent) is { } sent)
                    {
                        try { sent(Path.Combine(ReportsDirectory, zip)); }
                        catch (Exception) { /* the day's logs send it again with the next report */ }
                    }
                    // Which report the panel shows is asked on the host loop, where Send and NewReport change it: asked
                    // here, a send already on its way when the panel sent the same report again was looked at before
                    // Send made it the one shown, and the panel stayed on "Sending…" (Sourcery on fork #693).
                    var status = r.Outcome switch
                    {
                        BugReportOutcome.Sent when r.Issue is int n => $"sent|{n}|{r.Url}",
                        BugReportOutcome.Sent => "accepted",
                        BugReportOutcome.Retry => "queued",
                        _ => "rejected|" + r.Message,
                    };
                    _ui?.Post(() => { if (_state != null && zip == _current) _state.BugReportSendStatus = status; });
                }
            }
            catch (Exception) { /* next tick tries again */ }
        });
    }
}
