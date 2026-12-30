// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The field card's Session row (fork only; a tester asked for a count of the area and the time worked that starts
/// again each time the app is opened, 12 Dec 2026): the ground painted and the work time since AgOpenWeb was opened end
/// the Status frame's tail (f64, f64), read by <c>transport.js</c> only when the frame has them, and shown in the trip
/// block as "0.29 ha in 0:12". The card is as wide as its rows at every UI size with the compact look (it was 230 px at
/// least, whatever it held).
/// </summary>
[TestFixture]
public class SessionCountFrameTests
{
    /// <summary>The Status frame's tail bytes this adds.</summary>
    public const int TailBytes = 8 + 8;
    /// <summary>From where they start to the frame's end: they and every field written after them.</summary>
    public const int ToEnd = TailBytes + TractorRollTurnCardTests.TailBytes + TractorRollTurnCardTests.AfterTractorTurn;

    private static readonly StatusDto Base = Projector().BuildStatus();

    private static SceneProjector Projector()
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), udp, Substitute.For<INtripProfileService>(),
            Substitute.For<IFieldService>(), settings, Substitute.For<IVehicleProfileService>(), persist);
    }

    private static FieldDataDto Card(double sessionSqM, double sessionWorkS) =>
        new(120_000, 30_000, 30_000, 4_200, 3.1, 28_000, 92_000, 2.9, 11_400,
            WorkSeconds: 5_400, SectionsOnSeconds: 4_980, SessionPaintedSqM: sessionSqM, SessionWorkSeconds: sessionWorkS);

    private static byte[] Status(FieldDataDto? card) => WireCodec.EncodeStatus(Base with { FieldData = card });

    [Test]
    public void The_ground_and_the_work_since_the_app_opened_are_sixteen_bytes_of_the_Status_frame_s_tail()
    {
        byte[] early = Status(Card(0, 0)), late = Status(Card(2_900, 720));
        int at = late.Length - ToEnd;
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToDouble(late, at), Is.EqualTo(2_900), "the ground painted, m²");
            Assert.That(BitConverter.ToDouble(late, at + 8), Is.EqualTo(720), "the work, seconds");
            Assert.That(early.Length, Is.EqualTo(late.Length), "always written");
            Assert.That(late[..^ToEnd], Is.EqualTo(early[..^ToEnd]),
                "every byte before them as before: a page from before them reads the frame as it did");
            Assert.That(late[^(ToEnd - TailBytes)..], Is.EqualTo(early[^(ToEnd - TailBytes)..]), "and every byte after them");
        });
    }

    [Test]
    public void With_no_field_open_they_are_not_a_number()
    {
        byte[] frame = Status(null);
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToDouble(frame, frame.Length - ToEnd), Is.NaN);
            Assert.That(BitConverter.ToDouble(frame, frame.Length - ToEnd + 8), Is.NaN);
        });
    }

    [Test]
    public void The_page_reads_them_when_the_frame_has_them_and_nothing_from_an_older_host()
    {
        byte[] frame = Status(Card(2_900, 720));
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("session=2900 in 720 work=5400|"));
            Assert.That(RunTransport(frame[..^ToEnd]), Is.EqualTo("session=undefined in undefined work=5400|"),
                "a host from before them: not known, and the rest read as before");
        });
    }

    [Test]
    public void The_card_shows_them_in_the_trip_block_hidden_with_the_jobs_work_time()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html")).Replace("\r\n", "\n");
        Assert.That(Regex.IsMatch(page,
                @"<div class=""gc-row fx-fork-row""><span class=""gc-k"">Session:</span><span class=""gc-v"" id=""fc-session"">—</span></div>\n\s*<div class=""gc-row""><span class=""gc-k"">Trip area:</span>"),
            Is.True, "a fork row (Fork Extras › Ground left, time left and work time), just above Trip area");

        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js")).Replace("\r\n", "\n");
        Assert.That(js, Does.Contain("FC.session.textContent = Number.isFinite(fd.sessionSqM) && Number.isFinite(fd.sessionWorkS)\n"
                + "    ? tr('{area} in {time}', { area: fmtArea(fd.sessionSqM), time: fmtHoursMinutes(fd.sessionWorkS) }) : '—';"),
            "the area as the card's others, the time as Work time; — from a host from before it");
        Assert.That(js, Does.Contain("FC.name.replaceChildren(FC.nameField, FC.nameJob);"),
            "the title in two parts, the field's and the job's names written as text");
        Assert.That(js, Does.Not.Contain("FC.name.innerHTML"));
    }

    [Test]
    public void The_session_row_is_hidden_with_Ground_left_time_left_and_work_time_off_and_shown_with_it_on()
    {
        // Sourcery on fork #671: the class alone does not hide the row. The whole chain, as far as a test without a
        // browser can follow it: the row is in the card, the extra off puts its class on the body, the card's rule
        // hides the card's fork rows under that class, and no rule of the page shows the card's rows again with as much
        // weight (each rule that sets a row's display is written out here, so a new one fails this test). With the
        // extra on the body has no such class, and the rows show as the card's others (display: flex).
        var root = WwwRoot();
        var page = File.ReadAllText(Path.Combine(root, "index.html")).Replace("\r\n", "\n");
        int card = page.IndexOf("<div id=\"sb-fieldcard\">", StringComparison.Ordinal);
        int next = page.IndexOf("<div id=\"area-panel\"", card, StringComparison.Ordinal);
        int row = page.IndexOf("id=\"fc-session\"", StringComparison.Ordinal);
        var extras = File.ReadAllText(Path.Combine(root, "js", "fork-extras.js"));
        var rules = Directory.GetFiles(Path.Combine(root, "css"), "*.css")
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"(?<sel>[^{}]+)\{(?<body>[^{}]*)\}").Select(m =>
                (file: Path.GetFileName(f), sel: Regex.Replace(Regex.Replace(m.Groups["sel"].Value, @"/\*.*?\*/", "", RegexOptions.Singleline), @"\s+", " ").Trim(),
                 body: m.Groups["body"].Value)))
            .Where(r => Regex.IsMatch(r.body, @"(^|;|\s)display\s*:") && Regex.IsMatch(r.sel, @"gc-row|fx-fork-row|fc-session"))
            .Select(r => r.file + ": " + r.sel + " => " + Regex.Match(r.body, @"display\s*:\s*([^;!}]+)").Groups[1].Value.Trim())
            .OrderBy(r => r, StringComparer.Ordinal).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(card, Is.GreaterThanOrEqualTo(0));
            Assert.That(row, Is.GreaterThan(card).And.LessThan(next), "the Session row is in the field card");
            Assert.That(extras, Does.Contain("key: 'fieldLeft'"));
            Assert.That(extras, Does.Contain("document.body.classList.toggle('fx-off-' + x.key, !!(off & x.bit));"),
                "the extra off: fx-off-fieldLeft on the body; on: not");
            Assert.That(rules, Is.EqualTo(new[]
            {
                "fork-extras.css: body.fx-off-fieldLeft #sb-fieldcard .fx-fork-row, body:not(.fx-off-fieldLeft) #sb-fieldcard .fx-official-row => none",
                "map-hud.css: #area-panel .gc-row => flex",
                "map-hud.css: #sb-fieldcard .gc-row => flex",
                "map-hud.css: #sb-fieldcard .gc-row.fc-hide => none",
                "map-hud.css: #sb-gpscard .gc-row => flex",
                "map-hud.css: #sb-implcard .gc-row => flex",
            }), "off: hidden by the first (1 id, 2 classes, 1 element: more than any rule that shows a row); on: flex");
        });
    }

    [Test]
    public void With_the_compact_look_the_card_is_as_wide_as_its_rows_and_Remaining_reads_whole_per_cent()
    {
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        Assert.Multiple(() =>
        {
            Assert.That(css, Does.Contain("body:not(.fx-off-fieldCardLook) :is(#sb-fieldcard, #area-panel) { min-width: 160px; }"),
                "not 230 px whatever it holds: its own pixels, so it follows the UI size with the words");
            Assert.That(css, Does.Contain("body:not(.fx-off-fieldCardLook) #fc-name { display: flex; flex-wrap: wrap;"),
                "the job's name goes on the next line rather than widening the card");
        });

        Assert.That(RunLeftPct(look: true), Is.EqualTo("100|62|10|9.9|0.4|"), "whole per cent, one decimal while it reads under 10 (9.96 reads 10, not 10.0)");
        Assert.That(RunLeftPct(look: false), Is.EqualTo("100.0|61.9|10.0|9.9|0.4|"), "off: one decimal, as before");
    }

    // fmtLeftPct from js/overlays.js with Fork Extras › fieldCardLook on or off.
    private static string RunLeftPct(bool look)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        int start = js.IndexOf("function fmtLeftPct", StringComparison.Ordinal);
        int end = js.IndexOf("\n}\n", start, StringComparison.Ordinal);
        string fn = js[start..(end + 2)];
        return Node($$"""
            const FX = { FIELD_CARD_LOOK: 16777216 };
            const extraOn = bit => {{(look ? "true" : "false")}};
            {{fn}}
            for (const p of [100, 61.94, 9.96, 9.94, 0.42]) process.stdout.write(fmtLeftPct(p) + '|');
            """);
    }

    private static string RunTransport(byte[] frame)
    {
        string hello = Convert.ToBase64String(WireCodec.EncodeHello("c1", SwitchedFeature.WebCards));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var script = new StringBuilder("""
            const sockets = [];
            globalThis.window = { addEventListener() {} };
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.location = { protocol: 'http:', host: 'host', reload() {} };
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = () => 0;
            class FakeSocket {
              constructor() { this.readyState = 0; sockets.push(this); }
              send() {}
              close() {}
            }
            FakeSocket.CONNECTING = 0; FakeSocket.OPEN = 1;
            globalThis.WebSocket = FakeSocket;

            """);
        script.AppendLine(js);
        script.AppendLine($$"""
            const out = v => process.stdout.write(String(v));
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({
              onStatusBar: s => { const f = s.fieldData; out('session=' + f.sessionSqM + ' in ' + f.sessionWorkS + ' work=' + f.workS + '|'); },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-session-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script);
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(path);
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
            Assert.That(p.ExitCode, Is.Zero, stderr);
            return stdout.Result;
        }
        finally { File.Delete(path); }
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
