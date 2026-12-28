// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using AgOpenWeb.Services.BugReport;

namespace AgOpenWeb.Services.Tests;

/// <summary>Screenshots and files added to a bug report dump go under attachments/, within limits.</summary>
[TestFixture]
public class BugReportAttachmentsTests
{
    private string _zip = null!;

    [SetUp]
    public void SetUp()
    {
        _zip = Path.Combine(Path.GetTempPath(), "bratt_" + Guid.NewGuid().ToString("N") + ".zip");
        using var z = ZipFile.Open(_zip, ZipArchiveMode.Create);
        using var w = new StreamWriter(z.CreateEntry("system_info.txt").Open());
        w.Write("App Version: 1.0.0.0\n");
    }

    [TearDown] public void TearDown() => File.Delete(_zip);

    [Test]
    public void Add_PutsTheFileUnderAttachments_AndKeepsTheDump()
    {
        var (refusal, files) = BugReportAttachments.Add(_zip, "Screenshot 1.png", new byte[] { 1, 2, 3 });
        Assert.That(refusal, Is.EqualTo(BugReportAttachments.Refusal.None));
        Assert.That(files, Is.EqualTo(new[] { new BugReportAttachments.Attachment("Screenshot 1.png", 3) }));
        using var z = ZipFile.OpenRead(_zip);
        Assert.That(z.GetEntry("attachments/Screenshot 1.png"), Is.Not.Null);
        Assert.That(z.GetEntry("system_info.txt"), Is.Not.Null);
    }

    [Test]
    public void SameName_GetsANumber()
    {
        BugReportAttachments.Add(_zip, "photo.jpg", new byte[] { 1 });
        BugReportAttachments.Add(_zip, "photo.jpg", new byte[] { 2 });
        var (_, files) = BugReportAttachments.Add(_zip, "PHOTO.jpg", new byte[] { 3 });
        Assert.That(files.Select(f => f.Name), Is.EqualTo(new[] { "photo.jpg", "photo (2).jpg", "PHOTO (3).jpg" }));
    }

    [Test]
    public void Remove_TakesItOut()
    {
        BugReportAttachments.Add(_zip, "a.txt", new byte[] { 1 });
        BugReportAttachments.Add(_zip, "b.txt", new byte[] { 2 });
        Assert.That(BugReportAttachments.Remove(_zip, "a.txt").Select(f => f.Name), Is.EqualTo(new[] { "b.txt" }));
        Assert.That(BugReportAttachments.Remove(_zip, "nope.txt").Select(f => f.Name), Is.EqualTo(new[] { "b.txt" }));
    }

    [Test]
    public void Limits_EmptyTooLargeTooManyAndTotal()
    {
        Assert.That(BugReportAttachments.Add(_zip, "e.txt", Array.Empty<byte>()).Refusal, Is.EqualTo(BugReportAttachments.Refusal.Empty));
        Assert.That(BugReportAttachments.Add(_zip, "big.mp4", new byte[BugReportAttachments.MaxFileBytes + 1]).Refusal,
            Is.EqualTo(BugReportAttachments.Refusal.TooLarge));
        var nineteen = new byte[19 * 1024 * 1024];
        Assert.That(BugReportAttachments.Add(_zip, "v1.mp4", nineteen).Refusal, Is.EqualTo(BugReportAttachments.Refusal.None));
        Assert.That(BugReportAttachments.Add(_zip, "v2.mp4", nineteen).Refusal, Is.EqualTo(BugReportAttachments.Refusal.TotalTooLarge));
        for (int i = 0; i < BugReportAttachments.MaxFiles - 1; i++) BugReportAttachments.Add(_zip, $"n{i}.txt", new byte[] { 1 });
        Assert.That(BugReportAttachments.Add(_zip, "one-too-many.txt", new byte[] { 1 }).Refusal,
            Is.EqualTo(BugReportAttachments.Refusal.TooMany));
        Assert.That(BugReportAttachments.List(_zip), Has.Count.EqualTo(BugReportAttachments.MaxFiles));
    }

    /// <summary>The report with the file in it stays under the service's 50 MB (fork only: a report for Renato holds
    /// the whole day's logs, up to 40 MB of the zip; the service refused one over and the outbox dropped it, Sourcery
    /// on fork #645).</summary>
    [Test]
    public void A_file_that_would_take_the_report_past_the_services_limit_is_refused()
    {
        using (var z = ZipFile.Open(_zip, ZipArchiveMode.Update))
        using (var s = z.CreateEntry("day_logs/gps_2026-12-07.csv", CompressionLevel.NoCompression).Open())
            s.Write(new byte[40 * 1024 * 1024]);
        Assert.That(BugReportAttachments.Add(_zip, "photo.jpg", new byte[10 * 1024 * 1024]).Refusal,
            Is.EqualTo(BugReportAttachments.Refusal.ReportTooLarge));
        Assert.That(BugReportAttachments.Add(_zip, "screenshot.png", new byte[5 * 1024 * 1024]).Refusal,
            Is.EqualTo(BugReportAttachments.Refusal.None));
    }

    /// <summary>Near the limit a file is measured as it goes into the zip, deflated: a text file that packs to little is
    /// taken, one that does not pack is refused (Sourcery on fork #646).</summary>
    [Test]
    public void Near_the_limit_a_file_counts_as_the_size_it_packs_to()
    {
        using (var z = ZipFile.Open(_zip, ZipArchiveMode.Update))
        using (var s = z.CreateEntry("day_logs/gps_2026-12-07.csv", CompressionLevel.NoCompression).Open())
            s.Write(new byte[40 * 1024 * 1024]);
        var noise = new byte[10 * 1024 * 1024];
        new Random(7).NextBytes(noise);
        Assert.That(BugReportAttachments.Add(_zip, "noise.bin", noise).Refusal, Is.EqualTo(BugReportAttachments.Refusal.ReportTooLarge));
        var log = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("[12:00:00.000] [Information] Gps: fix 4\n", 250_000)));
        Assert.That(log.Length, Is.GreaterThan(9 * 1024 * 1024));
        Assert.That(BugReportAttachments.Add(_zip, "log.txt", log).Refusal, Is.EqualTo(BugReportAttachments.Refusal.None));
    }

    [TestCase("C:\\Users\\me\\Desktop\\shot.png", "shot.png")]
    [TestCase("../../etc/passwd", "passwd")]
    [TestCase("a<b>c:d|e?f*.txt", "a_b_c_d_e_f_.txt")]
    [TestCase("..hidden", "hidden")]
    [TestCase("   ", "attachment")]
    public void SafeName(string given, string expected) =>
        Assert.That(BugReportAttachments.SafeName(given), Is.EqualTo(expected));

    [Test]
    public void SafeName_LongNames_KeepTheirExtension()
    {
        var s = BugReportAttachments.SafeName(new string('x', 300) + ".png");
        Assert.That(s, Has.Length.EqualTo(100));
        Assert.That(s, Does.EndWith(".png"));
    }
}
