// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.RestorePoints;
using AgOpenWeb.Services.RestorePoints;

namespace AgOpenWeb.RemoteWiring;

// Fork only: File › Restore Settings. Each command goes to RestorePointService; the view model is not involved. They
// need control like every command; putting back or deleting a point is the installer lock's Resets part
// (InstallerLock.Owner), and the installer's own setup is saved or deleted only with the lock open (the service).
public static partial class RemoteServerWiring
{
    /// <summary>The restore points' state for the page (its snapshot, made on the host loop), and the settings sent to
    /// every screen again after a point is put back.</summary>
    internal static void WireRestorePoints(AgOpenWeb.RemoteServer.RemoteServerHost server, RestorePointService? points)
    {
        if (points is null) return;
        server.RestorePointsProvider = () => { var s = points.Snapshot; return (s.Version, s.Json); };
        points.Restored += (_, _) => server.ResendConfig();
    }

    /// <summary>
    /// The commands that change many settings at once keep a restore point first (host loop, after the installer lock's
    /// gate, so a command refused makes none): the Steer Wizard opened, Reset All Settings, a profile's Reset.
    /// </summary>
    internal static void KeepRestorePointBefore(RestorePointService points, string cmd)
    {
        RestorePointKind? kind = cmd switch
        {
            "wizard.open" => RestorePointKind.BeforeSteerWizard,
            "app.resetSettings" or "profile.reset" => RestorePointKind.BeforeReset,
            _ => null,
        };
        if (kind is { } k) points.Make(k, out _);
    }

    /// <summary>
    /// <c>restore.make</c> (a point by hand), <c>restore.saveInstaller</c>, <c>restore.delete|id</c>,
    /// <c>restore.diff|id</c> (empty clears it) and <c>restore.apply|id</c>, said by a toast. Nothing is put back while
    /// AutoSteer is on or the steer wizard is open (host loop).
    /// </summary>
    internal static void RestorePointCommand(RestorePointService points, AgOpenWeb.RemoteServer.RemoteServerHost server,
        string cmd, string arg, bool autoSteerOn, bool steerWizardOpen)
    {
        string? why;
        switch (cmd)
        {
            case "restore.make":
                if (points.Make(RestorePointKind.ByHand, out why) is not null) server.ShowToast("Restore point made");
                break;
            case "restore.saveInstaller":
                if (points.SaveInstaller(out why) is not null) server.ShowToast("The installer's setup is saved");
                break;
            case "restore.delete":
                if (points.Delete(arg, out why)) server.ShowToast("Restore point deleted");
                break;
            case "restore.diff":
                points.ShowDifferences(arg, out why);
                break;
            case "restore.apply":
                why = autoSteerOn ? "Turn AutoSteer off before putting settings back."
                    : steerWizardOpen ? "Close the Steer Wizard before putting settings back."
                    : null;
                if (why is null && points.Restore(arg, out why))
                {
                    server.ShowToast(why ?? "Settings put back. The ones before are kept as a restore point, so this can be undone.");
                    return;
                }
                break;
            default:
                why = null;
                break;
        }
        if (why is not null) server.ShowToast(why);
    }
}
