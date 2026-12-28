// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Services.GpsOut;

namespace AgOpenWeb.RemoteWiring;

// Fork only: GPS_Out started with the app (Docs/GPS_RECEIVERS.md, "NMEA out to another device"). Each command goes to
// GpsOutService; the view model is not involved. They need control like every command.
public static partial class RemoteServerWiring
{
    /// <summary>
    /// A <c>gpsout.*</c> command, on the host loop: <c>gpsout.path|text</c> (where GPS_Out.exe is),
    /// <c>gpsout.auto|1|0</c> (start it with the app) and <c>gpsout.start</c> (start it now).
    /// </summary>
    internal static void GpsOutCommand(GpsOutService gpsOut, string cmd, string arg)
    {
        switch (cmd)
        {
            case "gpsout.path": gpsOut.SetPath(arg); return;
            case "gpsout.auto": gpsOut.SetAutoStart(arg == "1"); return;
            case "gpsout.start": gpsOut.StartNow(); return;
        }
    }
}
