// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Desktop;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // One-shot crash-isolated imagery capture child (spawned by the host on a
        // boundary-on-map draw). SkiaSharp links libGL/libfontconfig and can hard-crash
        // on a headless board; running it here in a throwaway process means such a crash
        // never touches the guidance host. Must be the FIRST thing Main does — no host,
        // no Avalonia. See ImageryCaptureProcess.
        if (args.Length > 0 && args[0] == ImageryCaptureProcess.CaptureArg)
        {
            Environment.Exit(ImageryCaptureProcess.RunCli(args));
            return;
        }

        // One copy per computer. A second would share the module ports (ReuseAddress), talk
        // to the steering board, then crash on :5174; stop it before it loads anything.
        var single = SingleInstance.TryAcquire();
        if (single == null)
        {
            // A WinExe has no console, so say it in a box: a double-click that shows nothing
            // looks broken. The usual cause is the first copy still running (its window closed
            // or hidden), so the box says where to find it and how to end it.
            StartupMessage.Show(
                "AgOpenWeb is already running on this computer, so this second copy did not start.\n\n" +
                "Look for its window in the taskbar, or open http://localhost:5174 in a web browser.\n\n" +
                "If you cannot find it, end \"AgOpenWeb.Desktop\" in Task Manager (or restart the PC) and start it again.",
                error: false);
            Environment.Exit(1);
            return;
        }

        // Mode selection. The backend is identical in both modes; only how it's hosted differs.
        // The UI is always the browser/WebView at http://<host>:5174 — there is no native UI.
        //   --headless → display-less daemon (force; systemd / Windows Service).
        //   --launcher → in-process WebView launcher window (force; app-like).
        //   no flag    → Windows + macOS: the all-in-one WebView launcher (a desktop app);
        //                Linux: headless daemon (the SBC / mini-PC server case). Linux
        //                launcher bundles pass --launcher; daemon bundles pass --headless.
        bool forceHeadless = Array.IndexOf(args, "--headless") >= 0;
        bool forceLauncher = Array.IndexOf(args, "--launcher") >= 0;

        try
        {
            if (forceLauncher || ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && !forceHeadless))
                Launcher.LauncherEntry.Run(args);
            else
                HeadlessHost.RunAsync(args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Before this, a crash while the window was being made ended the program with no
            // word (the Windows build has no console). Keep the details and say so.
            var log = Launcher.LauncherEntry.LogStartFailure(ex);
            StartupMessage.Show("AgOpenWeb could not start.\n\n" + log, error: true);
            Environment.Exit(2);
        }
        GC.KeepAlive(single);
    }
}
