// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.InteropServices;

namespace AgOpenWeb.Desktop.Launcher;

/// <summary>
/// Windows-only checks run before creating the Photino/WebView2 window: whether the process
/// is elevated (so WebView2 data stays isolated) and whether the WebView2 Runtime is installed
/// (so we can fall back to the default browser instead of failing silently).
/// </summary>
internal static class WindowsWebViewCheck
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        out int tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.StdCall)]
    private static extern int GetAvailableCoreWebView2BrowserVersionString(
        IntPtr browserExecutableFolder,
        out IntPtr versionInfo);

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
                return false;
            if (!GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _))
                return false;
            return elevated != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    public static bool IsWebView2RuntimeInstalled()
    {
        if (!OperatingSystem.IsWindows()) return true;
        IntPtr versionInfo = IntPtr.Zero;
        try
        {
            int hr = GetAvailableCoreWebView2BrowserVersionString(IntPtr.Zero, out versionInfo);
            if (hr != 0 || versionInfo == IntPtr.Zero)
                return false;
            var version = Marshal.PtrToStringUni(versionInfo);
            return !string.IsNullOrWhiteSpace(version);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Do not falsely block startup if loader probing differs in a dev layout.
            return true;
        }
        finally
        {
            if (versionInfo != IntPtr.Zero) Marshal.FreeCoTaskMem(versionInfo);
        }
    }
}
