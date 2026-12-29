// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;

namespace AgOpenWeb.Services;

/// <summary>
/// Resolves the per-user folder where the desktop launcher stores its WebView2 user data
/// (<c>EBWebView</c>) so WebView2 never writes into the program folder. Standard and elevated
/// (Administrator) launches use separate subfolders so an accidental "Run as administrator"
/// cannot leave admin-owned files that block later normal launches.
/// </summary>
public static class WebViewUserDataPath
{
    public static string Resolve(string? localAppData, string? tempPath, bool isElevated)
    {
        var root = !string.IsNullOrWhiteSpace(localAppData)
            ? localAppData
            : !string.IsNullOrWhiteSpace(tempPath)
                ? tempPath
                : Path.GetTempPath();
        return Path.Combine(root, "AgOpenWeb", isElevated ? "WebView2-Admin" : "WebView2");
    }

    public static string ForCurrentUser(bool isElevated) =>
        Resolve(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.GetTempPath(),
            isElevated);
}
