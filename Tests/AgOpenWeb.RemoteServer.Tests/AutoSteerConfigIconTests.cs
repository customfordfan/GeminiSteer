// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using NUnit.Framework;
using SkiaSharp;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The left bar's AutoSteer Configuration button (and the steer wizard's AutoSteer card) shows a steering
/// wheel with a gear (fork only). Its picture, <c>icons/AutoSteerConf.png</c>, came from AgOpenGPS as a
/// blank glass tile: AgOpenGPS wrote the steer angle over it, and AgOpenWeb shows it as it is, so the
/// button was a grey square nobody could tell the steering settings by (an installer, 19 Dec 2026). The
/// picture is the Steer tab's wheel (<c>ST_SteerTab.png</c>) with the Settings button's small blue gear
/// (<c>Settings48.png</c>), each in its own colours: this holds that both are there, not the tile again.
/// </summary>
[TestFixture]
public class AutoSteerConfigIconTests
{
    [Test]
    public void The_AutoSteer_Configuration_button_shows_a_steering_wheel_and_a_gear()
    {
        using var icon = SKBitmap.Decode(Path.Combine(WwwRoot(), "icons", "AutoSteerConf.png"));
        Assert.That(icon, Is.Not.Null, "icons/AutoSteerConf.png reads as a picture");
        // Four times the left bar's 64 px pictures, square as they are: drawn again larger for a screen at 150 % or
        // 200 % (Tools/hires-icons.py, 21 Dec 2026); every place sizes it, so its size on the page is unchanged.
        Assert.That((icon.Width, icon.Height), Is.EqualTo((256, 256)), "four times the left bar's other pictures");
        int orange = 0, blue = 0;
        for (var y = 0; y < icon.Height; y++)
            for (var x = 0; x < icon.Width; x++)
            {
                var c = icon.GetPixel(x, y);
                if (c.Alpha <= 200) continue;
                if (c.Red > 200 && c.Green > 90 && c.Green < 190 && c.Blue < 80) orange++;      // the wheel's grips
                if (c.Blue > 150 && c.Red < 110 && c.Blue - c.Red > 70) blue++;                // the gear
            }
        // The blank tile has neither colour; the wheel and the gear have some 8500 and 3100 such pixels.
        Assert.That(orange, Is.GreaterThan(2400), "the wheel's orange grips");
        Assert.That(blue, Is.GreaterThan(1600), "the blue gear");
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
