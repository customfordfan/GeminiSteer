// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using AgOpenWeb.Models.MachinePictures;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// A machine picture pack's <c>machine.json</c> (<see cref="MachinePictureInfo"/>, Docs/MACHINE_PICTURES.md): read
/// as written by hand, every field checked, refused whole with the reason in words for the operator. Fork only.
/// </summary>
public class MachinePictureInfoTests
{
    private const int W = 400, H = 800;

    private const string Tractor = """
        {
          "format": "agopenweb-machine-picture",
          "version": 1,
          "name": "Red tractor",
          "author": "example-farmer",
          "licence": "CC BY 4.0",
          "kind": "tractor",
          "pixelsPerMetre": 100,
          "rearAxle": [200, 600],
          "frontAxle": [200, 330]
        }
        """;

    private const string Drill = """
        {
          "format": "agopenweb-machine-picture",
          "version": 1,
          "name": "Seed drill",
          "author": "example-farmer",
          "licence": "CC BY 4.0",
          "kind": "trailed",
          "pixelsPerMetre": 100,
          "hitch": [200, 20],
          "workLine": 520,
          "workWidth": 3
        }
        """;

    private static MachinePictureInfo? Parse(string json, out string? refusal, int w = W, int h = H) =>
        MachinePictureInfo.Parse(Encoding.UTF8.GetBytes(json), w, h, out refusal);

    private static string Refusal(string json, int w = W, int h = H)
    {
        Assert.That(Parse(json, out var refusal, w, h), Is.Null, "should be refused");
        return refusal!;
    }

    [Test]
    public void A_tractor_is_read_with_its_axles_and_wheelbase()
    {
        var info = Parse(Tractor, out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.That(info, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(info!.Name, Is.EqualTo("Red tractor"));
            Assert.That(info.Author, Is.EqualTo("example-farmer"));
            Assert.That(info.Licence, Is.EqualTo("CC BY 4.0"));
            Assert.That(info.Kind, Is.EqualTo(MachinePictureKind.Tractor));
            Assert.That(info.IsVehicle, Is.True);
            Assert.That(info.RearAxle, Is.EqualTo(new PicturePoint(200, 600)));
            Assert.That(info.FrontAxle, Is.EqualTo(new PicturePoint(200, 330)));
            Assert.That(info.Wheelbase, Is.EqualTo(2.7).Within(1e-9));
            Assert.That(double.IsNaN(info.WorkWidth), Is.True);
        });
    }

    [Test]
    public void An_implement_is_read_with_its_hitch_working_line_and_width()
    {
        var info = Parse(Drill, out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(info!.Kind, Is.EqualTo(MachinePictureKind.Trailed));
            Assert.That(info.IsVehicle, Is.False);
            Assert.That(info.Hitch, Is.EqualTo(new PicturePoint(200, 20)));
            Assert.That(info.WorkLine, Is.EqualTo(520));
            Assert.That(info.WorkWidth, Is.EqualTo(3));
            Assert.That(double.IsNaN(info.Wheelbase), Is.True);
        });
    }

    [Test]
    public void A_file_saved_with_a_byte_order_mark_is_read()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Tractor)).ToArray();
        var info = MachinePictureInfo.Parse(bytes, W, H, out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.That(info!.Name, Is.EqualTo("Red tractor"));
    }

    [Test]
    public void What_the_app_keeps_reads_back_the_same_and_holds_only_the_formats_fields()
    {
        var info = Parse(Tractor.Replace("\"version\": 1,", "\"version\": 1,\n  "), out _)!;
        byte[] kept = info.ToJson();
        var again = MachinePictureInfo.Parse(kept, W, H, out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.That(again, Is.EqualTo(info));
        string text = Encoding.UTF8.GetString(kept);
        Assert.That(text, Does.Contain("\"rearAxle\"").And.Not.Contain("\"hitch\""));

        var drill = Parse(Drill, out _)!;
        Assert.That(MachinePictureInfo.Parse(drill.ToJson(), W, H, out _), Is.EqualTo(drill));
        Assert.That(Encoding.UTF8.GetString(drill.ToJson()), Does.Contain("\"workWidth\"").And.Not.Contain("\"rearAxle\""));
    }

    [Test]
    public void A_name_with_quotes_and_accents_is_kept_as_written()
    {
        var info = Parse(Tractor.Replace("\"Red tractor\"", "\"Trator \\\"velho\\\" do João <b>\""), out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.That(info!.Name, Is.EqualTo("Trator \"velho\" do João <b>"));
        Assert.That(MachinePictureInfo.Parse(info.ToJson(), W, H, out _)!.Name, Is.EqualTo(info.Name));
    }

    [TestCase("tractor", MachinePictureKind.Tractor)]
    [TestCase("combine", MachinePictureKind.Combine)]
    [TestCase("articulated", MachinePictureKind.Articulated)]
    public void Every_vehicle_kind_is_read(string word, MachinePictureKind kind)
    {
        var info = Parse(Tractor.Replace("\"tractor\"", $"\"{word}\""), out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.That(info!.Kind, Is.EqualTo(kind));
        Assert.That(MachinePictureInfo.KindWord(kind), Is.EqualTo(word));
    }

    [Test]
    public void A_front_implement_works_ahead_of_its_hitch_and_a_rear_one_behind_it()
    {
        string front = Drill.Replace("\"trailed\"", "\"front\"").Replace("\"hitch\": [200, 20]", "\"hitch\": [200, 700]");
        Assert.That(Parse(front, out var r1)!.Kind, Is.EqualTo(MachinePictureKind.Front), r1);
        Assert.That(Refusal(Drill.Replace("\"trailed\"", "\"front\"")), Does.Contain("works ahead of its hitch"));
        Assert.That(Parse(Drill.Replace("\"trailed\"", "\"rear\""), out var r2)!.Kind, Is.EqualTo(MachinePictureKind.Rear), r2);
        Assert.That(Refusal(front.Replace("\"front\"", "\"rear\"")), Does.Contain("A rear implement works behind its hitch"));
    }

    [Test]
    public void A_pack_not_of_this_format_or_of_a_newer_version_is_refused_with_why()
    {
        Assert.That(Refusal(Tractor.Replace("agopenweb-machine-picture", "something-else")),
            Is.EqualTo("machine.json's \"format\" is not \"agopenweb-machine-picture\"."));
        Assert.That(Refusal(Tractor.Replace("\"version\": 1", "\"version\": 2")),
            Is.EqualTo("This pack is made for a newer version of AgOpenWeb (format version 2); this one reads version 1."));
        Assert.That(Refusal(Tractor.Replace("\"version\": 1", "\"version\": 0")), Is.EqualTo("machine.json's \"version\" must be 1."));
        Assert.That(Refusal(Tractor.Replace("\"version\": 1", "\"version\": 1.5")), Is.EqualTo("machine.json's \"version\" must be a whole number."));
        Assert.That(Refusal(Tractor.Replace("\"tractor\"", "\"truck\"")),
            Is.EqualTo("machine.json's \"kind\" must be tractor, combine, articulated, front, rear or trailed."));
    }

    [Test]
    public void A_file_that_is_not_one_json_object_is_refused()
    {
        Assert.That(Refusal("[1, 2]"), Is.EqualTo("machine.json is not one JSON object."));
        Assert.That(Refusal("{ \"format\": \"agopenweb-machine-picture\", }"), Does.StartWith("machine.json is not JSON the app reads"));
        Assert.That(Refusal(Tractor.Replace("\"version\": 1,", "\"version\": 1")), Does.StartWith("machine.json is not JSON the app reads (line"));
        Assert.That(Refusal("// a comment\n" + Tractor), Does.StartWith("machine.json is not JSON the app reads"));
        Assert.That(Refusal(Tractor.Replace("\"version\": 1,", "\"version\": 1, \"deep\": [[[[1]]]],")), Does.StartWith("machine.json is not JSON the app reads"));
    }

    [Test]
    public void A_field_named_twice_or_one_the_kind_does_not_have_is_refused()
    {
        Assert.That(Refusal(Tractor.Replace("\"version\": 1,", "\"version\": 1, \"name\": \"Other\",")),
            Is.EqualTo("machine.json names \"name\" twice."));
        Assert.That(Refusal(Tractor.Replace("\"version\": 1,", "\"version\": 1, \"workWidth\": 3,")),
            Is.EqualTo("machine.json has \"workWidth\", which a tractor picture does not have."));
        Assert.That(Refusal(Drill.Replace("\"version\": 1,", "\"version\": 1, \"script\": \"alert(1)\",")),
            Is.EqualTo("machine.json has \"script\", which a trailed picture does not have."));
        Assert.That(Refusal(Tractor.Replace("\r\n", "\n").Replace("  \"frontAxle\": [200, 330]\n", "").Replace("\"rearAxle\": [200, 600],", "\"rearAxle\": [200, 600]")),
            Is.EqualTo("machine.json has no \"frontAxle\"."));
    }

    [Test]
    public void Texts_must_be_short_and_have_no_control_characters()
    {
        Assert.That(Refusal(Tractor.Replace("\"Red tractor\"", "\"   \"")), Is.EqualTo("machine.json's \"name\" is empty."));
        Assert.That(Refusal(Tractor.Replace("\"Red tractor\"", "3")), Is.EqualTo("machine.json's \"name\" must be a text."));
        Assert.That(Refusal(Tractor.Replace("\"Red tractor\"", "\"" + new string('a', 61) + "\"")),
            Is.EqualTo("machine.json's \"name\" is longer than 60 characters."));
        Assert.That(Refusal(Tractor.Replace("\"example-farmer\"", "\"a\\nb\"")),
            Is.EqualTo("machine.json's \"author\" has a control character in it."));
        Assert.That(Refusal(Tractor.Replace("\"example-farmer\"", "\"a\\u202Eb\"")),
            Is.EqualTo("machine.json's \"author\" has a control character in it."), "a right-to-left override is a format character");
        Assert.That(Refusal(Tractor.Replace("\"CC BY 4.0\"", "\"" + new string('a', 41) + "\"")),
            Is.EqualTo("machine.json's \"licence\" is longer than 40 characters."));
    }

    [Test]
    public void Numbers_and_points_must_be_real_and_within_their_limits()
    {
        Assert.That(Refusal(Tractor.Replace("\"pixelsPerMetre\": 100", "\"pixelsPerMetre\": \"100\"")),
            Is.EqualTo("machine.json's \"pixelsPerMetre\" must be a number."));
        Assert.That(Refusal(Tractor.Replace("\"pixelsPerMetre\": 100", "\"pixelsPerMetre\": 4")),
            Is.EqualTo("machine.json's \"pixelsPerMetre\" must be 5 to 1000."));
        Assert.That(Refusal(Tractor.Replace("\"pixelsPerMetre\": 100", "\"pixelsPerMetre\": 1e400")),
            Is.EqualTo("machine.json's \"pixelsPerMetre\" must be a number."));
        Assert.That(Refusal(Tractor.Replace("[200, 600]", "[200]")),
            Is.EqualTo("machine.json's \"rearAxle\" must be [x, y], in pixels from the picture's top left corner."));
        Assert.That(Refusal(Tractor.Replace("[200, 600]", "[200, \"600\"]")), Is.EqualTo("machine.json's \"rearAxle\" must be two numbers."));
        Assert.That(Refusal(Tractor.Replace("[200, 600]", "[200, 801]")),
            Is.EqualTo("machine.json's \"rearAxle\" is outside the picture (400 by 800 pixels)."));
        Assert.That(Refusal(Drill.Replace("\"workWidth\": 3", "\"workWidth\": 61")), Is.EqualTo("machine.json's \"workWidth\" must be 0.1 to 60."));
        Assert.That(Refusal(Drill.Replace("\"workLine\": 520", "\"workLine\": 900")), Is.EqualTo("machine.json's \"workLine\" must be 0 to 800."));
    }

    [Test]
    public void A_scale_that_makes_the_machine_too_big_or_its_axles_wrong_is_refused()
    {
        Assert.That(Refusal(Tractor.Replace("\"pixelsPerMetre\": 100", "\"pixelsPerMetre\": 5"), 400, 800),
            Is.EqualTo("At 5 pixels per metre the picture covers more than 80 m: check pixelsPerMetre."));
        Assert.That(Refusal(Tractor.Replace("[200, 330]", "[200, 650]")),
            Is.EqualTo("frontAxle must be above rearAxle: the picture's front is up."));
        Assert.That(Refusal(Tractor.Replace("[200, 330]", "[200, 580]")),
            Is.EqualTo("The axles are 0.2 m apart at this scale; a wheelbase is 0.5 to 20 m: check pixelsPerMetre."));
        Assert.That(Refusal(Tractor.Replace("[200, 330]", "[230, 330]")),
            Is.EqualTo("frontAxle must be straight above rearAxle (the machine drawn straight, front up)."));
        Assert.That(Refusal(Tractor, 0, 800), Is.EqualTo("The picture has no size."));
    }

    [Test]
    public void A_file_over_16_KB_is_refused_before_it_is_read()
    {
        string big = Tractor.Replace("\"version\": 1,", "\"version\": 1," + new string(' ', 17000));
        Assert.That(Refusal(big), Is.EqualTo("machine.json is larger than 16 KB."));
    }

    [Test]
    public void A_pack_id_is_16_lower_case_hex_digits()
    {
        Assert.That(MachinePictureInfo.IsPackId("0123456789abcdef"), Is.True);
        Assert.That(MachinePictureInfo.IsPackId("0123456789ABCDEF"), Is.False);
        Assert.That(MachinePictureInfo.IsPackId("0123456789abcde"), Is.False);
        Assert.That(MachinePictureInfo.IsPackId("../../etc/passwd"), Is.False);
        Assert.That(MachinePictureInfo.IsPackId(""), Is.False);
        Assert.That(MachinePictureInfo.IsPackId(null), Is.False);
    }

    [Test]
    public void A_pngs_size_is_read_from_its_header_alone()
    {
        var png = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            0, 0, 0x01, 0x90, 0, 0, 0x03, 0x20 }.CopyTo(png, 0);
        Assert.That(PngHeader.HasSignature(png), Is.True);
        Assert.That(PngHeader.TryReadSize(png, out int w, out int h), Is.True);
        Assert.That((w, h), Is.EqualTo((400, 800)));

        Assert.That(PngHeader.TryReadSize(png.AsSpan(0, 20), out _, out _), Is.False, "too short");
        var notIhdr = (byte[])png.Clone();
        notIhdr[12] = (byte)'X';
        Assert.That(PngHeader.TryReadSize(notIhdr, out _, out _), Is.False);
        var zero = (byte[])png.Clone();
        zero[18] = zero[19] = 0;
        Assert.That(PngHeader.TryReadSize(zero, out _, out _), Is.False);
        var huge = (byte[])png.Clone();
        huge[16] = 0x80;
        Assert.That(PngHeader.TryReadSize(huge, out _, out _), Is.False, "over int.MaxValue");
        Assert.That(PngHeader.HasSignature("GIF89a.."u8), Is.False);
    }
}
