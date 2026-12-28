// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgOpenWeb.Models.MachinePictures;

/// <summary>What a machine picture draws: a vehicle (tractor, combine, articulated tractor) or an implement (front,
/// rear 3-point, trailed). The numbers are sent in the Config frame; keep them.</summary>
public enum MachinePictureKind : byte
{
    Tractor = 0,
    Combine = 1,
    Articulated = 2,
    Front = 3,
    Rear = 4,
    Trailed = 5,
}

/// <summary>A point of the picture, in its pixels from the top left corner (x right, y down).</summary>
public readonly record struct PicturePoint(double X, double Y);

/// <summary>
/// What a machine picture pack's <c>machine.json</c> says, every field checked (fork only, Docs/MACHINE_PICTURES.md).
/// A pack is a top view of one machine drawn by a user, front up, at its own scale: <see cref="PixelsPerMetre"/>. A
/// vehicle names where its rear and front axles are; an implement where it hitches, where it works and how wide.
/// The app only draws it: guidance, sections, coverage and turns keep the profile's measures.
/// </summary>
public sealed record MachinePictureInfo
{
    /// <summary>The <c>format</c> a pack's <c>machine.json</c> must name.</summary>
    public const string Format = "agopenweb-machine-picture";

    /// <summary>The format version this build reads.</summary>
    public const int Version = 1;

    /// <summary>The longest name and author, and the longest licence, in characters.</summary>
    public const int MaxName = 60;
    public const int MaxLicence = 40;

    /// <summary>The scale a picture may have, pixels per metre.</summary>
    public const double MinPixelsPerMetre = 5;
    public const double MaxPixelsPerMetre = 1000;

    /// <summary>The most a picture may cover each way on the ground, metres.</summary>
    public const double MaxExtentM = 80;

    /// <summary>A vehicle's axles: how far apart they may be, and how far to one side of each other, metres.</summary>
    public const double MinWheelbaseM = 0.5;
    public const double MaxWheelbaseM = 20;
    public const double MaxAxleSideM = 0.2;

    /// <summary>The width an implement may work, metres.</summary>
    public const double MinWorkWidthM = 0.1;
    public const double MaxWorkWidthM = 60;

    public required string Name { get; init; }
    public required string Author { get; init; }
    public required string Licence { get; init; }
    public required MachinePictureKind Kind { get; init; }
    public required double PixelsPerMetre { get; init; }

    /// <summary>A vehicle's axles (NaN for an implement).</summary>
    public PicturePoint RearAxle { get; init; } = new(double.NaN, double.NaN);
    public PicturePoint FrontAxle { get; init; } = new(double.NaN, double.NaN);

    /// <summary>An implement's hitch point, the line it works on (pixels from the top) and its working width in metres
    /// (NaN for a vehicle).</summary>
    public PicturePoint Hitch { get; init; } = new(double.NaN, double.NaN);
    public double WorkLine { get; init; } = double.NaN;
    public double WorkWidth { get; init; } = double.NaN;

    public bool IsVehicle => IsVehicleKind(Kind);

    /// <summary>A vehicle's wheelbase as drawn, metres (NaN for an implement).</summary>
    public double Wheelbase => IsVehicle ? (RearAxle.Y - FrontAxle.Y) / PixelsPerMetre : double.NaN;

    public static bool IsVehicleKind(MachinePictureKind kind) => kind <= MachinePictureKind.Articulated;

    /// <summary>Whether the text is a pack's id as the app makes it (the name of its folder): 16 lower-case hex
    /// digits.</summary>
    public static bool IsPackId(string? id)
    {
        if (id is not { Length: 16 }) return false;
        foreach (char c in id)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /// <summary>The kind's word in <c>machine.json</c>.</summary>
    public static string KindWord(MachinePictureKind kind) => kind switch
    {
        MachinePictureKind.Tractor => "tractor",
        MachinePictureKind.Combine => "combine",
        MachinePictureKind.Articulated => "articulated",
        MachinePictureKind.Front => "front",
        MachinePictureKind.Rear => "rear",
        _ => "trailed",
    };

    private static readonly string[] Common = { "format", "version", "name", "author", "licence", "kind", "pixelsPerMetre" };
    private static readonly string[] VehicleKeys = { "rearAxle", "frontAxle" };
    private static readonly string[] ImplementKeys = { "hitch", "workLine", "workWidth" };

    /// <summary>
    /// Read and check a pack's <c>machine.json</c> for a picture <paramref name="width"/> by <paramref name="height"/>
    /// pixels. Only the fields of the format are taken, each once, each a real number within its limits or a short text
    /// with no control characters; a point must lie in the picture. Null with the reason, in words for the operator,
    /// when anything is wrong.
    /// </summary>
    public static MachinePictureInfo? Parse(ReadOnlySpan<byte> json, int width, int height, out string? refusal)
    {
        refusal = null;
        try
        {
            return ParseOrThrow(json, width, height);
        }
        catch (PackRefused r)
        {
            refusal = r.Message;
            return null;
        }
        catch (JsonException ex)
        {
            refusal = ex.LineNumber is long line
                ? $"machine.json is not JSON the app reads (line {line + 1}): a comma, a quote or a bracket?"
                : "machine.json is not JSON the app reads.";
            return null;
        }
    }

    private sealed class PackRefused(string message) : Exception(message);

    private static MachinePictureInfo ParseOrThrow(ReadOnlySpan<byte> json, int width, int height)
    {
        if (json.Length > MaxJsonBytes) throw new PackRefused($"machine.json is larger than {MaxJsonBytes / 1024} KB.");
        if (width <= 0 || height <= 0) throw new PackRefused("The picture has no size.");
        // A file saved by Windows Notepad may begin with the UTF-8 byte order mark, which the JSON reader does not take.
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        using var doc = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new PackRefused("machine.json is not one JSON object.");

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in root.EnumerateObject())
        {
            if (!fields.TryAdd(p.Name, p.Value)) throw new PackRefused($"machine.json names \"{Shorten(p.Name)}\" twice.");
        }

        string format = Text(fields, "format", 60);
        if (format != Format) throw new PackRefused($"machine.json's \"format\" is not \"{Format}\".");
        int version = WholeNumber(fields, "version");
        if (version > Version)
            throw new PackRefused($"This pack is made for a newer version of AgOpenWeb (format version {version}); this one reads version {Version}.");
        if (version != Version) throw new PackRefused($"machine.json's \"version\" must be {Version}.");

        string kindWord = Text(fields, "kind", 20);
        MachinePictureKind kind = kindWord switch
        {
            "tractor" => MachinePictureKind.Tractor,
            "combine" => MachinePictureKind.Combine,
            "articulated" => MachinePictureKind.Articulated,
            "front" => MachinePictureKind.Front,
            "rear" => MachinePictureKind.Rear,
            "trailed" => MachinePictureKind.Trailed,
            _ => throw new PackRefused("machine.json's \"kind\" must be tractor, combine, articulated, front, rear or trailed."),
        };
        bool vehicle = IsVehicleKind(kind);

        var allowed = new HashSet<string>(Common, StringComparer.Ordinal);
        allowed.UnionWith(vehicle ? VehicleKeys : ImplementKeys);
        foreach (var name in fields.Keys)
        {
            if (!allowed.Contains(name))
                throw new PackRefused($"machine.json has \"{Shorten(name)}\", which a {kindWord} picture does not have.");
        }

        var info = new MachinePictureInfo
        {
            Name = Text(fields, "name", MaxName),
            Author = Text(fields, "author", MaxName),
            Licence = Text(fields, "licence", MaxLicence),
            Kind = kind,
            PixelsPerMetre = Number(fields, "pixelsPerMetre", MinPixelsPerMetre, MaxPixelsPerMetre),
        };
        double ppm = info.PixelsPerMetre;
        if (width / ppm > MaxExtentM || height / ppm > MaxExtentM)
            throw new PackRefused($"At {Num(ppm)} pixels per metre the picture covers more than {Num(MaxExtentM)} m: check pixelsPerMetre.");

        if (vehicle)
        {
            var rear = Point(fields, "rearAxle", width, height);
            var front = Point(fields, "frontAxle", width, height);
            double wheelbase = (rear.Y - front.Y) / ppm;
            if (wheelbase <= 0) throw new PackRefused("frontAxle must be above rearAxle: the picture's front is up.");
            if (wheelbase < MinWheelbaseM || wheelbase > MaxWheelbaseM)
                throw new PackRefused($"The axles are {Num(wheelbase)} m apart at this scale; a wheelbase is {Num(MinWheelbaseM)} to {Num(MaxWheelbaseM)} m: check pixelsPerMetre.");
            if (Math.Abs(rear.X - front.X) / ppm > MaxAxleSideM)
                throw new PackRefused("frontAxle must be straight above rearAxle (the machine drawn straight, front up).");
            return info with { RearAxle = rear, FrontAxle = front };
        }

        var hitch = Point(fields, "hitch", width, height);
        double workLine = Number(fields, "workLine", 0, height);
        double workWidth = Number(fields, "workWidth", MinWorkWidthM, MaxWorkWidthM);
        if (kind == MachinePictureKind.Front && workLine > hitch.Y)
            throw new PackRefused("A front implement works ahead of its hitch: workLine must be above the hitch (smaller y).");
        if (kind != MachinePictureKind.Front && workLine < hitch.Y)
            throw new PackRefused($"A {kindWord} implement works behind its hitch: workLine must be below the hitch (larger y).");
        return info with { Hitch = hitch, WorkLine = workLine, WorkWidth = workWidth };
    }

    /// <summary>The most a <c>machine.json</c> may be, bytes.</summary>
    public const int MaxJsonBytes = 16 * 1024;

    private static string Text(Dictionary<string, JsonElement> fields, string name, int max)
    {
        var v = Field(fields, name);
        if (v.ValueKind != JsonValueKind.String) throw new PackRefused($"machine.json's \"{name}\" must be a text.");
        string s = (v.GetString() ?? "").Trim();
        if (s.Length == 0) throw new PackRefused($"machine.json's \"{name}\" is empty.");
        if (s.Length > max) throw new PackRefused($"machine.json's \"{name}\" is longer than {max} characters.");
        foreach (char c in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw new PackRefused($"machine.json's \"{name}\" has a control character in it.");
        }
        return s;
    }

    private static double Number(Dictionary<string, JsonElement> fields, string name, double min, double max)
    {
        var v = Field(fields, name);
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d))
            throw new PackRefused($"machine.json's \"{name}\" must be a number.");
        if (d < min || d > max) throw new PackRefused($"machine.json's \"{name}\" must be {Num(min)} to {Num(max)}.");
        return d;
    }

    private static int WholeNumber(Dictionary<string, JsonElement> fields, string name)
    {
        var v = Field(fields, name);
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n))
            throw new PackRefused($"machine.json's \"{name}\" must be a whole number.");
        return n;
    }

    private static PicturePoint Point(Dictionary<string, JsonElement> fields, string name, int width, int height)
    {
        var v = Field(fields, name);
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 2)
            throw new PackRefused($"machine.json's \"{name}\" must be [x, y], in pixels from the picture's top left corner.");
        double x = 0, y = 0;
        int i = 0;
        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double d) || !double.IsFinite(d))
                throw new PackRefused($"machine.json's \"{name}\" must be two numbers.");
            if (i++ == 0) x = d; else y = d;
        }
        if (x < 0 || x > width || y < 0 || y > height)
            throw new PackRefused($"machine.json's \"{name}\" is outside the picture ({width} by {height} pixels).");
        return new PicturePoint(x, y);
    }

    private static JsonElement Field(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var v) ? v : throw new PackRefused($"machine.json has no \"{name}\".");

    private static string Shorten(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (sb.Length >= 30) { sb.Append('…'); break; }
            sb.Append(char.IsControl(c) ? '?' : c);
        }
        return sb.ToString();
    }

    private static string Num(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The pack's <c>machine.json</c> as the app keeps it: only the format's fields, in its order. What a
    /// user's file had besides (spaces, the order) is not kept; the id of a pack is made from these bytes.</summary>
    public byte[] ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteNumber("version", Version);
            w.WriteString("name", Name);
            w.WriteString("author", Author);
            w.WriteString("licence", Licence);
            w.WriteString("kind", KindWord(Kind));
            w.WriteNumber("pixelsPerMetre", PixelsPerMetre);
            if (IsVehicle)
            {
                WritePoint(w, "rearAxle", RearAxle);
                WritePoint(w, "frontAxle", FrontAxle);
            }
            else
            {
                WritePoint(w, "hitch", Hitch);
                w.WriteNumber("workLine", WorkLine);
                w.WriteNumber("workWidth", WorkWidth);
            }
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static void WritePoint(Utf8JsonWriter w, string name, PicturePoint p)
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(p.X);
        w.WriteNumberValue(p.Y);
        w.WriteEndArray();
    }
}

/// <summary>The size a PNG says it is, read from its header alone (nothing decoded).</summary>
public static class PngHeader
{
    private static ReadOnlySpan<byte> Signature => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>Whether the bytes start as a PNG does.</summary>
    public static bool HasSignature(ReadOnlySpan<byte> bytes) => bytes.Length >= 8 && bytes[..8].SequenceEqual(Signature);

    /// <summary>The width and height in the PNG's IHDR, which must come first; false when the bytes are not that.</summary>
    public static bool TryReadSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 24 || !HasSignature(bytes)) return false;
        if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R') return false;
        long w = (long)bytes[16] << 24 | (long)bytes[17] << 16 | (long)bytes[18] << 8 | bytes[19];
        long h = (long)bytes[20] << 24 | (long)bytes[21] << 16 | (long)bytes[22] << 8 | bytes[23];
        if (w <= 0 || h <= 0 || w > int.MaxValue || h > int.MaxValue) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }
}
