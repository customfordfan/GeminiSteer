// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using AgOpenWeb.Services;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests;

[TestFixture]
public class WebViewUserDataPathTests
{
    [Test]
    public void Normal_user_uses_WebView2_folder_under_LocalAppData()
    {
        var path = WebViewUserDataPath.Resolve(@"C:\Users\Farmer\AppData\Local", @"C:\Temp", isElevated: false);
        Assert.That(path, Is.EqualTo(Path.Combine(@"C:\Users\Farmer\AppData\Local", "AgOpenWeb", "WebView2")));
    }

    [Test]
    public void Elevated_launch_uses_separate_WebView2_Admin_folder()
    {
        var normal = WebViewUserDataPath.Resolve(@"C:\Users\Farmer\AppData\Local", @"C:\Temp", isElevated: false);
        var admin = WebViewUserDataPath.Resolve(@"C:\Users\Farmer\AppData\Local", @"C:\Temp", isElevated: true);
        Assert.That(admin, Is.EqualTo(Path.Combine(@"C:\Users\Farmer\AppData\Local", "AgOpenWeb", "WebView2-Admin")));
        Assert.That(admin, Is.Not.EqualTo(normal));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void Blank_LocalAppData_falls_back_to_temp_path(string? localAppData)
    {
        var normal = WebViewUserDataPath.Resolve(localAppData, @"C:\Temp", isElevated: false);
        var admin = WebViewUserDataPath.Resolve(localAppData, @"C:\Temp", isElevated: true);
        Assert.That(normal, Is.EqualTo(Path.Combine(@"C:\Temp", "AgOpenWeb", "WebView2")));
        Assert.That(admin, Is.EqualTo(Path.Combine(@"C:\Temp", "AgOpenWeb", "WebView2-Admin")));
    }
}
