// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.InteropServices;

namespace AgOpenWeb.Desktop;

/// <summary>
/// Tells the person at the keyboard why the program could not start. The Windows build is a
/// WinExe: it has no console, so a line written to the console (a second copy refused, a crash
/// before the window opens) was seen by nobody and a double-click looked like it did nothing.
/// A plain Windows message box needs no window of ours. Elsewhere the text goes to the console
/// as before.
/// </summary>
static class StartupMessage
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    private const uint Ok = 0x0;
    private const uint IconInformation = 0x40;
    private const uint IconError = 0x10;

    public static void Show(string text, bool error)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                MessageBox(IntPtr.Zero, text, "AgOpenWeb - GeminiSteer", Ok | (error ? IconError : IconInformation));
                return;
            }
        }
        catch { /* fall through to the console */ }
        Console.Error.WriteLine(text);
    }
}
