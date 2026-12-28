// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Text;
using AgOpenWeb.Models.MachinePictures;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.MachinePictures;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Machine picture packs (<see cref="MachinePictureService"/>, Docs/MACHINE_PICTURES.md): a .zip read by its two names
/// alone and counted as it is unpacked, its picture written again, kept in a folder the app names, listed, read back at
/// the next start, saved again as a .zip, deleted. The picture's pixels are the recoder's (SkiaSharp in the app, tested
/// in RemoteServer.Tests); here a recoder that hands the bytes back. Fork only.
/// </summary>
[TestFixture]
public class MachinePictureServiceTests
{
    private string _folder = null!;
    private FakeRecoder _recoder = null!;
    private MachinePictureService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "machinepictures_" + Guid.NewGuid().ToString("N"));
        _recoder = new FakeRecoder();
        _service = new MachinePictureService(_recoder, null, _folder);
        _service.Start();
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    /// <summary>Hands the picture back as it came, unless told otherwise: the size its header says.</summary>
    private sealed class FakeRecoder : IPictureRecoder
    {
        public string? Refuse;
        public int ShrinkBy;
        public int Calls;

        public byte[]? RecodePng(byte[] png, int maxSide, out int width, out int height, out string? refusal)
        {
            Calls++;
            refusal = Refuse;
            PngHeader.TryReadSize(png, out width, out height);
            width -= ShrinkBy;
            return Refuse is null ? png : null;
        }
    }

    /// <summary>A PNG's signature and IHDR saying its size, then <paramref name="extra"/> bytes: enough for the header
    /// checks; the fake recoder never decodes it.</summary>
    internal static byte[] FakePng(int width, int height, int extra = 100, byte fill = 7)
    {
        var png = new byte[24 + extra];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(png, 0);
        png[16] = (byte)(width >> 24); png[17] = (byte)(width >> 16); png[18] = (byte)(width >> 8); png[19] = (byte)width;
        png[20] = (byte)(height >> 24); png[21] = (byte)(height >> 16); png[22] = (byte)(height >> 8); png[23] = (byte)height;
        Array.Fill(png, fill, 24, extra);
        return png;
    }

    internal static string TractorJson(string name = "Red tractor") => $$"""
        {
          "format": "agopenweb-machine-picture",
          "version": 1,
          "name": "{{name}}",
          "author": "example-farmer",
          "licence": "CC BY 4.0",
          "kind": "tractor",
          "pixelsPerMetre": 100,
          "rearAxle": [200, 600],
          "frontAxle": [200, 330]
        }
        """;

    internal static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                s.Write(bytes);
            }
        }
        return ms.ToArray();
    }

    internal static byte[] Pack(string json, byte[]? png = null) =>
        Zip(("picture.png", png ?? FakePng(400, 800)), ("machine.json", Encoding.UTF8.GetBytes(json)));

    private string Refusal(byte[] zip)
    {
        var r = _service.Import(zip);
        Assert.That(r.Ok, Is.False, "should be refused");
        Assert.That(r.Pack, Is.Null);
        return r.Message;
    }

    [Test]
    public void A_pack_is_imported_into_a_folder_the_app_names_and_listed()
    {
        long before = _service.Version;
        var png = FakePng(400, 800);
        var r = _service.Import(Pack(TractorJson(), png));

        Assert.That(r.Ok, Is.True, r.Message);
        Assert.That(r.Message, Is.EqualTo("\"Red tractor\" imported."));
        Assert.That(r.AlreadyThere, Is.False);
        var pack = r.Pack!;
        Assert.Multiple(() =>
        {
            Assert.That(MachinePictureService.IsId(pack.Id), Is.True);
            Assert.That(pack.Info.Name, Is.EqualTo("Red tractor"));
            Assert.That(pack.Info.Kind, Is.EqualTo(MachinePictureKind.Tractor));
            Assert.That((pack.Width, pack.Height), Is.EqualTo((400, 800)));
            Assert.That(_service.Packs, Is.EqualTo(new[] { pack }));
            Assert.That(_service.Find(pack.Id), Is.SameAs(pack));
            Assert.That(_service.Version, Is.GreaterThan(before));
            Assert.That(_recoder.Calls, Is.EqualTo(1), "the picture is written again before it is kept");
        });

        string dir = Path.Combine(_folder, pack.Id);
        Assert.That(Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal),
            Is.EqualTo(new[] { "machine.json", "picture.png" }));
        Assert.That(File.ReadAllBytes(Path.Combine(dir, "machine.json")), Is.EqualTo(pack.Info.ToJson()),
            "only the format's fields, as the app writes them");
        Assert.That(_service.ReadPicture(pack.Id), Is.EqualTo(png));
        Assert.That(pack.Bytes, Is.EqualTo(png.Length + pack.Info.ToJson().Length));
        Assert.That(Directory.GetDirectories(_folder), Has.Length.EqualTo(1), "no folder left half made");
    }

    [Test]
    public void The_same_pack_again_is_already_there_and_another_gets_a_folder_of_its_own()
    {
        var first = _service.Import(Pack(TractorJson()));
        long version = _service.Version;
        var again = _service.Import(Pack(TractorJson().Replace("\"version\": 1,", "\"version\":    1,")));
        Assert.That(again.Ok, Is.True);
        Assert.That(again.AlreadyThere, Is.True);
        Assert.That(again.Pack!.Id, Is.EqualTo(first.Pack!.Id), "the id is made from the files as the app keeps them");
        Assert.That(again.Message, Is.EqualTo("\"Red tractor\" is already imported."));
        Assert.That(_service.Version, Is.EqualTo(version));

        var other = _service.Import(Pack(TractorJson("Blue tractor")));
        Assert.That(other.Pack!.Id, Is.Not.EqualTo(first.Pack.Id));
        Assert.That(_service.Packs.Select(p => p.Info.Name), Is.EqualTo(new[] { "Blue tractor", "Red tractor" }), "listed by name");
    }

    [Test]
    public void The_packs_are_read_back_at_the_next_start_and_a_half_made_import_is_removed()
    {
        var pack = _service.Import(Pack(TractorJson())).Pack!;
        Directory.CreateDirectory(Path.Combine(_folder, ".importing-0123"));
        File.WriteAllText(Path.Combine(_folder, ".importing-0123", "picture.png"), "half");
        Directory.CreateDirectory(Path.Combine(_folder, "not-an-id"));
        string broken = Path.Combine(_folder, "0123456789abcdef");
        Directory.CreateDirectory(broken);
        File.WriteAllBytes(Path.Combine(broken, "picture.png"), FakePng(400, 800));
        File.WriteAllText(Path.Combine(broken, "machine.json"), "{ not json");

        var next = new MachinePictureService(new FakeRecoder(), null, _folder);
        next.Start();

        Assert.That(next.Packs.Select(p => p.Id), Is.EqualTo(new[] { pack.Id }), "a folder that does not read is not listed");
        Assert.That(next.Packs[0].Info, Is.EqualTo(pack.Info));
        Assert.That(next.Packs[0].Bytes, Is.EqualTo(pack.Bytes));
        Assert.That(Directory.Exists(Path.Combine(_folder, ".importing-0123")), Is.False);
        Assert.That(Directory.Exists(Path.Combine(_folder, "not-an-id")), Is.True, "what the app did not make is left alone");
        Assert.That(Directory.Exists(broken), Is.True, "a folder that does not read is left as it is");
    }

    [Test]
    public void A_start_with_no_folder_has_no_packs()
    {
        var none = new MachinePictureService(new FakeRecoder(), null, Path.Combine(_folder, "nowhere"));
        none.Start();
        Assert.That(none.Packs, Is.Empty);
        Assert.That(none.Report(), Is.EqualTo("none"));
    }

    [Test]
    public void A_pack_is_saved_again_as_a_zip_that_imports_as_the_same_pack()
    {
        var pack = _service.Import(Pack(TractorJson())).Pack!;
        byte[] zip = _service.BuildZip(pack.Id)!;
        var (png, json, refusal) = MachinePictureService.ReadZip(zip);
        Assert.That(refusal, Is.Null);
        Assert.That(png, Is.EqualTo(_service.ReadPicture(pack.Id)));
        Assert.That(json, Is.EqualTo(pack.Info.ToJson()));

        Assert.That(_service.Delete(pack.Id, out _), Is.True);
        var back = _service.Import(zip);
        Assert.That(back.Ok, Is.True, back.Message);
        Assert.That(back.AlreadyThere, Is.False);
        Assert.That(back.Pack!.Id, Is.EqualTo(pack.Id));
    }

    [Test]
    public void A_pack_is_deleted_with_its_folder()
    {
        var pack = _service.Import(Pack(TractorJson())).Pack!;
        long version = _service.Version;
        Assert.That(_service.Delete(pack.Id, out var message), Is.True);
        Assert.That(message, Is.EqualTo("\"Red tractor\" deleted."));
        Assert.That(_service.Packs, Is.Empty);
        Assert.That(_service.Version, Is.GreaterThan(version));
        Assert.That(Directory.Exists(Path.Combine(_folder, pack.Id)), Is.False);
        Assert.That(_service.ReadPicture(pack.Id), Is.Null);
        Assert.That(_service.BuildZip(pack.Id), Is.Null);

        Assert.That(_service.Delete(pack.Id, out message), Is.False);
        Assert.That(message, Is.EqualTo("That machine picture is not there."));
    }

    [Test]
    public void Nothing_outside_a_packs_own_folder_is_read_or_deleted_by_its_id()
    {
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(_folder).FullName, "picture.png"), "x");
        foreach (var id in new[] { "../picture.png", "..", "", null, "0123456789ABCDEF", "0123456789abcdef/../.." })
        {
            Assert.That(_service.Find(id), Is.Null, id);
            Assert.That(_service.ReadPicture(id), Is.Null, id);
            Assert.That(_service.BuildZip(id), Is.Null, id);
            Assert.That(_service.Delete(id, out _), Is.False, id);
        }
        Assert.That(File.Exists(Path.Combine(_folder, "picture.png")), Is.True);
    }

    [Test]
    public void A_zip_with_anything_but_the_two_files_at_its_top_is_refused_with_why()
    {
        var png = FakePng(400, 800);
        var json = Encoding.UTF8.GetBytes(TractorJson());
        Assert.Multiple(() =>
        {
            Assert.That(Refusal(Array.Empty<byte>()), Is.EqualTo("The file is empty."));
            Assert.That(Refusal(png), Is.EqualTo("The file is not a .zip. A machine picture is a .zip with picture.png and machine.json in it."));
            Assert.That(Refusal(new byte[MachinePictureService.MaxZipBytes + 1]), Is.EqualTo("The file is larger than 5 MB."));
            Assert.That(Refusal(Zip(("picture.png", png))), Is.EqualTo("The zip has no machine.json."));
            Assert.That(Refusal(Zip(("machine.json", json))), Is.EqualTo("The zip has no picture.png."));
            Assert.That(Refusal(Zip(("picture.png", png), ("machine.json", json), ("picture.png", png))),
                Is.EqualTo("The zip has picture.png twice."));
            Assert.That(Refusal(Zip(("picture.png", png), ("machine.json", json), ("readme.txt", new byte[] { 1 }))),
                Is.EqualTo("The zip has a file the app does not read: readme.txt. A machine picture has only picture.png and machine.json."));
            Assert.That(Refusal(Zip(("tractor/picture.png", png), ("tractor/machine.json", json))),
                Is.EqualTo("The zip has a folder or a path in it (tractor/picture.png): put picture.png and machine.json at the top of the zip, not in a folder."));
            Assert.That(Refusal(Zip(("picture.png", png), ("machine.json", json), ("../../evil.png", png))),
                Does.StartWith("The zip has a folder or a path in it (../../evil.png)"));
            Assert.That(Refusal(Zip(("picture.png", png), ("machine.json", json), ("__MACOSX/._picture.png", new byte[] { 1 }))),
                Is.EqualTo("The zip has __MACOSX in it (a Mac adds it): make the zip again with only picture.png and machine.json."));
            Assert.That(Refusal(Zip(("Picture.PNG", png), ("machine.json", json))),
                Does.StartWith("The zip has a file the app does not read: Picture.PNG."), "the names as written, nothing else");
            var damaged = Pack(TractorJson());
            Array.Fill(damaged, (byte)0, 30, damaged.Length - 30);
            Assert.That(Refusal(damaged), Is.EqualTo("The zip can't be read: damaged, locked with a password, or packed in a way the app does not read."));
        });
        Assert.That(_recoder.Calls, Is.Zero, "nothing refused reaches the decoder");
        Assert.That(Directory.Exists(_folder) ? Directory.GetFileSystemEntries(_folder) : Array.Empty<string>(), Is.Empty);
    }

    [Test]
    public void A_file_that_unpacks_past_its_limit_is_given_up_whatever_the_zip_says()
    {
        // 5 MB of zeros pack into a few KB: counted as it is unpacked, it is refused at 4 MB.
        var bomb = FakePng(400, 800, extra: 5 * 1024 * 1024, fill: 0);
        var zip = Pack(TractorJson(), bomb);
        Assert.That(zip.Length, Is.LessThan(MachinePictureService.MaxZipBytes));
        Assert.That(Refusal(zip), Is.EqualTo("picture.png is larger than 4 MB."));

        var bigJson = Zip(("picture.png", FakePng(400, 800)), ("machine.json", Encoding.UTF8.GetBytes(TractorJson() + new string(' ', 17 * 1024))));
        Assert.That(Refusal(bigJson), Is.EqualTo("machine.json is larger than 16 KB."));
        Assert.That(_recoder.Calls, Is.Zero);
    }

    [Test]
    public void A_picture_that_is_no_png_or_too_large_never_reaches_the_decoder()
    {
        Assert.That(Refusal(Pack(TractorJson(), Encoding.ASCII.GetBytes("GIF89a this is no png at all, long enough"))),
            Is.EqualTo("picture.png is not a PNG picture."));
        Assert.That(Refusal(Pack(TractorJson(), FakePng(4096, 800))), Is.EqualTo("picture.png is 4096 by 800 pixels; it may have at most 2048 each way."));
        Assert.That(Refusal(Pack(TractorJson().Replace("\"tractor\"", "\"truck\""))),
            Is.EqualTo("machine.json's \"kind\" must be tractor, combine, articulated, front, rear or trailed."));
        Assert.That(_recoder.Calls, Is.Zero);
    }

    [Test]
    public void A_picture_the_decoder_refuses_or_reads_as_another_size_is_refused()
    {
        _recoder.Refuse = "picture.png could not be read as a picture.";
        Assert.That(Refusal(Pack(TractorJson())), Is.EqualTo("picture.png could not be read as a picture."));
        _recoder.Refuse = null;
        _recoder.ShrinkBy = 1;
        Assert.That(Refusal(Pack(TractorJson())), Is.EqualTo("picture.png is not a PNG the app reads."));
        Assert.That(_service.Packs, Is.Empty);
    }

    [Test]
    public void At_most_fifty_packs_are_kept()
    {
        for (int i = 0; i < MachinePictureService.MaxPacks; i++)
            Assert.That(_service.Import(Pack(TractorJson($"Tractor {i}"))).Ok, Is.True);
        Assert.That(Refusal(Pack(TractorJson("One more"))), Is.EqualTo("There are already 50 machine pictures: delete one first."));
        Assert.That(_service.Import(Pack(TractorJson("Tractor 3"))).AlreadyThere, Is.True, "one already there is still found");
    }

    [Test]
    public void The_bug_reports_line_names_each_pack_and_no_picture()
    {
        var pack = _service.Import(Pack(TractorJson())).Pack!;
        string report = _service.Report();
        Assert.That(report, Does.StartWith("1, 0 KB; \"Red tractor\" by example-farmer (tractor, 400x800 px, 100 px/m, 0 KB, " + pack.Id + ")"));
    }

    [TestCase("Red tractor (v2)!", "Red-tractor--v2.zip")]
    [TestCase("Trator do João", "Trator-do-Jo-o.zip")]
    [TestCase("çã", "machine-picture.zip")]
    [TestCase("../../x", "x.zip")]
    public void The_zips_file_name_is_made_from_the_packs_name(string name, string file)
    {
        var info = new MachinePictureInfo { Name = name, Author = "a", Licence = "l", Kind = MachinePictureKind.Tractor, PixelsPerMetre = 100 };
        Assert.That(MachinePictureService.ZipFileName(new MachinePicturePack("0123456789abcdef", info, 1, 1, 1)), Is.EqualTo(file));
    }
}
