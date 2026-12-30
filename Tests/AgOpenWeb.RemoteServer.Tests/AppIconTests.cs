// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SkiaSharp;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The app's icon on Android, macOS, Linux and the web app is the logo Windows (<c>agopenweb.ico</c>)
/// and iOS (<c>appicon-1024.png</c>) show. Android had a placeholder of two green arrows
/// (<c>drawable/icon.xml</c>, "Simple GPS/tractor icon placeholder"), the macOS bundle no icon at all
/// (the Dock showed the generic one), and the Linux launcher's menu entry and the web app the map's
/// tractor (<c>TractorAoG.png</c>, from before the logo). <c>Tools/app-icons.py</c> makes them all from
/// the iOS icon. In this fork the logo's pin is Case red (<c>Tools/fork-app-icon.py</c>), so the fork's
/// app, installed beside the official one, is told apart by its icon.
/// </summary>
[TestFixture]
public class AppIconTests
{
    private static readonly (string Name, int Scale4)[] Densities =
        { ("mdpi", 4), ("hdpi", 6), ("xhdpi", 8), ("xxhdpi", 12), ("xxxhdpi", 16) };

    [Test]
    public void Android_launcher_icon_is_the_logo_at_every_density()
    {
        var head = Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Android");
        var res = Path.Combine(head, "Resources");
        Assert.That(File.ReadAllText(Path.Combine(head, "MainActivity.cs")), Does.Contain("Icon = \"@mipmap/icon\""), "the launcher's icon");
        Assert.That(File.ReadAllText(Path.Combine(head, "AndroidApp.cs")), Does.Contain("Icon = \"@mipmap/icon\""), "the icon Settings and the app list show");
        Assert.That(File.Exists(Path.Combine(res, "drawable", "icon.xml")), Is.False, "the placeholder of two arrows is gone");

        var adaptive = File.ReadAllText(Path.Combine(res, "mipmap-anydpi-v26", "icon.xml"));
        Assert.That(adaptive, Does.Contain("<adaptive-icon")
            .And.Contain("android:drawable=\"@color/icon_background\"")
            .And.Contain("android:drawable=\"@mipmap/icon_foreground\""));
        Assert.That(File.ReadAllText(Path.Combine(res, "values", "icon_background.xml")), Does.Contain("<color name=\"icon_background\">"));

        foreach (var (name, scale4) in Densities)
        {
            var folder = Path.Combine(res, "mipmap-" + name);
            using (var legacy = Decode(Path.Combine(folder, "icon.png")))
            {
                Assert.That((legacy.Width, legacy.Height), Is.EqualTo((48 * scale4 / 4, 48 * scale4 / 4)), $"{name} icon.png is 48 dp");
                Assert.That(legacy.GetPixel(0, 0).Alpha, Is.EqualTo(0), $"{name} icon.png: the logo cut out of the white");
                Assert.That(legacy.GetPixel(legacy.Width / 2, legacy.Height / 2).Alpha, Is.EqualTo(255), $"{name} icon.png: the logo itself");
                AssertIsTheLogo(legacy, $"{name} icon.png");
            }
            using var fg = Decode(Path.Combine(folder, "icon_foreground.png"));
            int px = 108 * scale4 / 4;
            Assert.That((fg.Width, fg.Height), Is.EqualTo((px, px)), $"{name} icon_foreground.png is 108 dp");
            // Every launcher mask keeps the 66 dp circle in the middle: the logo must lie within it.
            double safe = 33.0 * scale4 / 4, c = px / 2.0;
            int outside = 0;
            for (int y = 0; y < px; y++)
                for (int x = 0; x < px; x++)
                    if (fg.GetPixel(x, y).Alpha > 8 && Math.Sqrt(Math.Pow(x + 0.5 - c, 2) + Math.Pow(y + 0.5 - c, 2)) > safe)
                        outside++;
            Assert.That(outside, Is.Zero, $"{name} icon_foreground.png: logo pixels outside the 66 dp safe circle");
            Assert.That(fg.GetPixel(px / 2, px / 2).Alpha, Is.EqualTo(255), $"{name} icon_foreground.png: the logo in the middle");
            AssertIsTheLogo(fg, $"{name} icon_foreground.png");
        }
    }

    [Test]
    public void Mac_app_carries_the_logo()
    {
        var root = RepoRoot();
        var script = File.ReadAllText(Path.Combine(root, "deploy", "macos", "package.sh"));
        Assert.That(script, Does.Contain("Platforms/AgOpenWeb.Desktop/Assets/agopenweb.icns\" \"$APP/Contents/Resources/AgOpenWeb.icns\""),
            "the .icns goes into the bundle's Resources");
        Assert.That(script, Does.Contain("<key>CFBundleIconFile</key><string>AgOpenWeb</string>"), "Info.plist names it");

        var icns = File.ReadAllBytes(Path.Combine(root, "Platforms", "AgOpenWeb.Desktop", "Assets", "agopenweb.icns"));
        Assert.That(Encoding.ASCII.GetString(icns, 0, 4), Is.EqualTo("icns"));
        Assert.That(BinaryPrimitives.ReadUInt32BigEndian(icns.AsSpan(4)), Is.EqualTo((uint)icns.Length), "the file's own length");
        byte[]? big = null;
        var types = new System.Collections.Generic.List<string>();
        for (int at = 8; at + 8 <= icns.Length;)
        {
            var type = Encoding.ASCII.GetString(icns, at, 4);
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(icns.AsSpan(at + 4));
            Assert.That(len, Is.GreaterThanOrEqualTo(8).And.LessThanOrEqualTo(icns.Length - at), $"entry {type}");
            types.Add(type);
            if (type == "ic10") big = icns.AsSpan(at + 8, len - 8).ToArray();
            at += len;
        }
        Assert.That(types, Does.Contain("ic07").And.Contain("ic08").And.Contain("ic09"), "128, 256 and 512 px");
        Assert.That(big, Is.Not.Null, "the 1024 px entry (ic10)");
        using var image = SKBitmap.Decode(big);
        Assert.That((image.Width, image.Height), Is.EqualTo((1024, 1024)));
        Assert.That(image.GetPixel(0, 0).Alpha, Is.EqualTo(0), "the logo cut out of the white");
        Assert.That(image.GetPixel(512, 512).Alpha, Is.EqualTo(255), "the logo itself");
        AssertIsTheLogo(image, "agopenweb.icns");
    }

    [Test]
    public void Linux_menu_entry_carries_the_logo()
    {
        var root = RepoRoot();
        var script = File.ReadAllText(Path.Combine(root, "deploy", "linux", "launcher", "package.sh"));
        Assert.That(script, Does.Contain("cp \"$REPO_ROOT/Platforms/AgOpenWeb.Desktop/Assets/agopenweb.png\" \"$STAGE/AgOpenWeb.png\""),
            "the menu entry's icon (install.sh puts AgOpenWeb.png in the .desktop file)");
        Assert.That(script, Does.Not.Contain("TractorAoG.png"), "not the map's tractor");
        using var icon = Decode(Path.Combine(root, "Platforms", "AgOpenWeb.Desktop", "Assets", "agopenweb.png"));
        Assert.That((icon.Width, icon.Height), Is.EqualTo((256, 256)));
        Assert.That(icon.GetPixel(0, 0).Alpha, Is.EqualTo(0), "the logo cut out of the white");
        Assert.That(icon.GetPixel(128, 128).Alpha, Is.EqualTo(255), "the logo itself");
        AssertIsTheLogo(icon, "agopenweb.png");
    }

    [Test]
    public void Web_app_icons_are_the_logo()
    {
        var www = Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(www, "manifest.webmanifest")));
        var icons = manifest.RootElement.GetProperty("icons").EnumerateArray().ToList();
        Assert.That(icons.Select(i => i.GetProperty("purpose").GetString()), Does.Contain("any").And.Contain("maskable"));
        foreach (var entry in icons)
        {
            var src = entry.GetProperty("src").GetString()!;
            var purpose = entry.GetProperty("purpose").GetString();
            int size = int.Parse(entry.GetProperty("sizes").GetString()!.Split('x')[0]);
            using var icon = Decode(Path.Combine(www, src.TrimStart('/')));
            Assert.That((icon.Width, icon.Height), Is.EqualTo((size, size)), $"{src} is {size} px, as the manifest says");
            AssertIsTheLogo(icon, src);
            if (purpose == "maskable")
            {
                // A maskable icon is cut to the platform's shape: opaque all over, the logo within the
                // circle of 40 % of its size that every mask keeps.
                double c = size / 2.0, safe = 0.4 * size;
                int seeThrough = 0, outside = 0;
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        var p = icon.GetPixel(x, y);
                        if (p.Alpha < 255) seeThrough++;
                        if (Math.Min(p.Red, Math.Min(p.Green, p.Blue)) < 250 && Math.Sqrt(Math.Pow(x + 0.5 - c, 2) + Math.Pow(y + 0.5 - c, 2)) > safe)
                            outside++;
                    }
                Assert.That(seeThrough, Is.Zero, $"{src}: a maskable icon is opaque");
                Assert.That(outside, Is.Zero, $"{src}: logo pixels outside the safe circle");
            }
            else
            {
                Assert.That(icon.GetPixel(0, 0).Alpha, Is.EqualTo(0), $"{src}: the logo cut out of the white");
                Assert.That(icon.GetPixel(size / 2, size / 2).Alpha, Is.EqualTo(255), $"{src}: the logo itself");
            }
        }

        // iOS's home screen takes the apple-touch-icon, and fills what is see-through with black.
        var html = File.ReadAllText(Path.Combine(www, "index.html"));
        Assert.That(html, Does.Contain("<link rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/icons/apple-touch-icon.png\">"));
        using var touch = Decode(Path.Combine(www, "icons", "apple-touch-icon.png"));
        Assert.That((touch.Width, touch.Height), Is.EqualTo((180, 180)));
        Assert.That(touch.GetPixel(0, 0).Alpha, Is.EqualTo(255), "opaque, as the iOS app's own icon");
        AssertIsTheLogo(touch, "apple-touch-icon.png");
    }

    /// <summary>(Fork only.) Windows and iOS show the fork's logo too: the iOS icon is the picture every
    /// other icon is made from (<c>Tools/app-icons.py</c>), and <c>agopenweb.ico</c> carries it at every size
    /// Windows asks for. Both are made from the official logo by <c>Tools/fork-app-icon.py</c>.</summary>
    [Test]
    public void Windows_and_iOS_icons_are_the_forks_logo()
    {
        var root = RepoRoot();
        using (var ios = Decode(Path.Combine(root, "Platforms", "AgOpenWeb.iOS", "Assets.xcassets", "AppIcon.appiconset", "appicon-1024.png")))
        {
            Assert.That((ios.Width, ios.Height), Is.EqualTo((1024, 1024)));
            Assert.That(ios.GetPixel(0, 0).Alpha, Is.EqualTo(255), "the iOS icon is opaque, on its white square");
            AssertIsTheLogo(ios, "appicon-1024.png");
        }

        var ico = File.ReadAllBytes(Path.Combine(root, "Platforms", "AgOpenWeb.Desktop", "Assets", "agopenweb.ico"));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)), Is.EqualTo(1), "an icon file");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        var sizes = new System.Collections.Generic.List<int>();
        for (int i = 0; i < count; i++)
        {
            var entry = ico.AsSpan(6 + 16 * i, 16);
            int size = entry[0] == 0 ? 256 : entry[0];
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            int offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            using var image = SKBitmap.Decode(ico.AsSpan(offset, length).ToArray());
            Assert.That(image, Is.Not.Null, $"agopenweb.ico's {size} px picture decodes");
            Assert.That((image!.Width, image.Height), Is.EqualTo((size, size)), $"agopenweb.ico's {size} px picture");
            Assert.That(image.GetPixel(0, 0).Alpha, Is.EqualTo(0), $"agopenweb.ico, {size} px: the logo cut out of the white");
            Assert.That(image.GetPixel(size / 2, size / 2).Alpha, Is.EqualTo(255), $"agopenweb.ico, {size} px: the logo itself");
            AssertIsTheLogo(image, $"agopenweb.ico, {size} px");
            sizes.Add(size);
        }
        Assert.That(sizes, Is.SupersetOf(new[] { 16, 24, 32, 48, 64, 128, 256 }), "every size Windows asks for");
    }

    /// <summary>The fork's logo (fork only; the official app's test asks for its green pin): the official logo
    /// with its pin turned Case red by <c>Tools/fork-app-icon.py</c>, so most of the coloured pixels (not white,
    /// not see-through) are red, and its fields are still green. The official green pin, the map's tractor, the
    /// docs site's red tractor and the placeholder's arrows are not.</summary>
    internal static void AssertIsTheLogo(SKBitmap icon, string what)
    {
        int coloured = 0, red = 0, green = 0;
        for (int y = 0; y < icon.Height; y++)
            for (int x = 0; x < icon.Width; x++)
            {
                var p = icon.GetPixel(x, y);
                if (p.Alpha <= 200 || Math.Min(p.Red, Math.Min(p.Green, p.Blue)) >= 225) continue;
                coloured++;
                if (p.Red > p.Green + 30 && p.Red > p.Blue + 30) red++;
                if (p.Green > p.Red + 30 && p.Green > p.Blue + 30) green++;
            }
        Assert.That(coloured, Is.GreaterThan(0), $"{what}: a picture");
        Assert.That((double)red / coloured, Is.GreaterThan(0.5), $"{what}: the fork's logo (its pin red), not another picture");
        Assert.That((double)green / coloured, Is.GreaterThan(0.05), $"{what}: the logo's fields (green) are still there");
    }

    private static SKBitmap Decode(string path)
    {
        Assert.That(File.Exists(path), Is.True, path);
        return SKBitmap.Decode(path) ?? throw new AssertionException("does not decode: " + path);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return dir!.FullName;
    }
}
