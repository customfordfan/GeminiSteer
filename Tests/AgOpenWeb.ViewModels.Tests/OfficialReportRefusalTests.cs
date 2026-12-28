// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.BugReport;
using AgOpenWeb.Services.Logging;
using NUnit.Framework;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Fork only: no report goes to the official maintainers' service. It takes reports only from builds of the official
/// repository's own commits (403 UNKNOWN_BUILD for any other), and Chris asked for reports from the official version
/// only (17 Dec 2026); until then only a report holding some of the day's logs was kept from it (Sourcery on fork #645
/// and #646). What a screen's Send Report does, and that only the screen in control makes or sends a report, is
/// <c>BugReportToRenatoCommandTests</c>.
/// </summary>
[TestFixture]
public class OfficialReportRefusalTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "official-refusal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Zip(string name, params string[] entries)
    {
        using var z = ZipFile.Open(Path.Combine(_dir, name), ZipArchiveMode.Create);
        foreach (var e in entries)
            using (var w = new StreamWriter(z.CreateEntry(e).Open())) w.Write("x\n");
        return name;
    }

    [Test]
    public void No_report_is_for_the_official_service_whatever_it_holds()
    {
        File.WriteAllText(Path.Combine(_dir, "broken.zip"), "not a zip");
        Assert.Multiple(() =>
        {
            foreach (var zip in new[]
            {
                Zip("plain.zip", "system_info.txt", "logs.txt"),
                Zip("whole.zip", "logs.txt", DayLogService.ReportFolder + "gps_2026-12-07.csv", DayLogService.RangesEntry),
                "broken.zip",
                "gone.zip",
            })
                Assert.That(BugReportRemote.WhyNotOfficialAt(Path.Combine(_dir, zip)), Is.EqualTo(BugReportRemote.NotForOfficial), zip);
        });
    }

    private sealed class CountingService : HttpMessageHandler
    {
        public int Posts;
        public string? LastUrl;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Posts);
            LastUrl = request.RequestUri?.AbsoluteUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") });
        }
    }

    [Test]
    public async Task A_report_an_earlier_build_queued_for_the_official_service_is_taken_out_and_one_for_Renato_is_sent()
    {   // Queued by a build that still offered the official maintainers, it went at the next start or retry.
        using var service = new CountingService();
        var earlier = new BugReportOutbox(_dir, service);
        earlier.Enqueue(Zip("plain.zip", "system_info.txt", "logs.txt"), new BugReportMeta("t", "d", "", "en"));
        earlier.Enqueue(Zip("days.zip", "logs.txt", DayLogService.ReportFolder + "log_2026-12-07.txt"), new BugReportMeta("t", "d", "", "en"));
        earlier.Enqueue(Zip("renato.zip", "system_info.txt"), new BugReportMeta("", "", "renatorgr", "en"), BugReportRemote.DefaultForkEndpoint);

        var outbox = new BugReportOutbox(_dir, service, whyNotToOwnService: BugReportRemote.WhyNotOfficialAt);
        var results = await outbox.SendDueAsync();

        Assert.Multiple(() =>
        {
            Assert.That(service.Posts, Is.EqualTo(1), "only Renato's");
            Assert.That(service.LastUrl, Is.EqualTo(BugReportRemote.DefaultForkEndpoint.AbsoluteUri));
            Assert.That(results, Has.Count.EqualTo(3));
            foreach (var (zip, r) in results)
            {
                if (zip == "renato.zip") Assert.That(r.Outcome, Is.EqualTo(BugReportOutcome.Sent), zip);
                else
                {
                    Assert.That(r.Outcome, Is.EqualTo(BugReportOutcome.Rejected), zip);
                    Assert.That(r.Message, Is.EqualTo(BugReportRemote.NotForOfficial), zip);
                }
            }
            Assert.That(outbox.Pending, Is.Zero, "none left to try again");
        });
    }

    [Test]
    public async Task A_report_sent_again_to_Renato_as_its_entry_for_the_official_service_is_refused_is_kept_and_sent()
    {   // An earlier build's entry for the official service, and the same zip sent again from the panel (to Renato's
        // service) between the pass reading that entry and taking it out (Sourcery on fork #693): the outbox's own
        // question comes in that gap, so the test sends it again there.
        using var service = new CountingService();
        var zip = Zip("again.zip", "system_info.txt", "logs.txt");
        new BugReportOutbox(_dir, service).Enqueue(zip, new BugReportMeta("t", "d", "", "en"));
        BugReportOutbox outbox = null!;
        int asked = 0;
        outbox = new BugReportOutbox(_dir, service, whyNotToOwnService: path =>
        {
            if (Interlocked.Increment(ref asked) == 1)
                outbox.Enqueue(zip, new BugReportMeta("", "", "renatorgr", "en"), BugReportRemote.DefaultForkEndpoint);
            return BugReportRemote.WhyNotOfficialAt(path);
        });

        var first = await outbox.SendDueAsync();
        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(1), "the earlier build's entry was asked about");
            Assert.That(service.Posts, Is.Zero, "nothing sent to the official service");
            Assert.That(first, Is.Empty, "nothing told of the entry refused: the one sent again stands");
            Assert.That(outbox.Pending, Is.EqualTo(1), "the report sent again is still queued");
            Assert.That(File.ReadAllText(Path.Combine(_dir, "outbox", zip + ".json")),
                Does.Contain(BugReportRemote.DefaultForkEndpoint.AbsoluteUri), "for Renato's service");
        });

        var second = await outbox.SendDueAsync();
        Assert.Multiple(() =>
        {
            Assert.That(service.Posts, Is.EqualTo(1));
            Assert.That(service.LastUrl, Is.EqualTo(BugReportRemote.DefaultForkEndpoint.AbsoluteUri));
            Assert.That(second, Has.Count.EqualTo(1));
            Assert.That(second[0].Result.Outcome, Is.EqualTo(BugReportOutcome.Sent));
            Assert.That(outbox.Pending, Is.Zero);
        });
    }
}
