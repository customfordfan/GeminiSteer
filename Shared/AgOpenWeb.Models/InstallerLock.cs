// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models;

/// <summary>
/// A part of the app the installer can lock with a PIN (fork only; File / Application Menu › *Installer Lock*,
/// <c>InstallerLockService</c>). While it is locked its doors are hidden on every screen (<c>data-il="key"</c>,
/// <c>js/installer-lock.js</c>) and the host refuses the commands that change what it holds
/// (<see cref="InstallerLock.Owner"/>). Asked by an installer (19 Dec 2026): customers pressed the Steer Wizard after a
/// good set-up and changed everything. The bits are the Status frame's; the settings file keeps the keys.
/// </summary>
[Flags]
public enum InstallerLockItem : uint
{
    None = 0,
    SteerWizard = 1,
    AutoSteer = 2,
    Roll = 4,
    Resets = 8,
    Vehicle = 16,
    Tool = 32,
    Profiles = 64,
    ForkPages = 128,
}

/// <summary>One part the lock can hold: its bit, the key it is kept and sent under, its name.</summary>
public sealed record InstallerLockItemInfo(InstallerLockItem Item, string Key, string Name);

/// <summary>
/// The installer lock's rule (fork only): which parts there are, which command belongs to which, and what a PIN is.
/// Pure: the PIN, the parts chosen and whether it is open now are <c>InstallerLockService</c>'s.
/// <para>
/// Not a security boundary: anyone with the settings folder can take the lock off (deleting <c>InstallerLock.json</c>),
/// and the PIN goes over the local network as the other commands do. It keeps a customer from changing by mistake what
/// the installer set up.
/// </para>
/// </summary>
public static class InstallerLock
{
    /// <summary>Every part, in the page's order. The page's own list (<c>js/installer-lock.js</c>) has the same keys and bits.</summary>
    public static IReadOnlyList<InstallerLockItemInfo> All { get; } = new[]
    {
        new InstallerLockItemInfo(InstallerLockItem.SteerWizard, "steerWizard", "Steer Wizard"),
        new InstallerLockItemInfo(InstallerLockItem.AutoSteer, "autoSteer", "AutoSteer Configuration, Smart WAS and Tune on Line"),
        new InstallerLockItemInfo(InstallerLockItem.Roll, "roll", "Roll Correction and Vehicle › Roll"),
        new InstallerLockItemInfo(InstallerLockItem.Resets, "resets", "Reset All Settings, Reset of a profile and putting back a restore point"),
        new InstallerLockItemInfo(InstallerLockItem.Vehicle, "vehicle", "Vehicle Configuration"),
        new InstallerLockItemInfo(InstallerLockItem.Tool, "tool", "Tool Configuration (implement, U-turn, machine)"),
        new InstallerLockItemInfo(InstallerLockItem.Profiles, "profiles", "New, Rename and Delete of profiles"),
        new InstallerLockItemInfo(InstallerLockItem.ForkPages, "forkPages", "Fork Extras and Bar Buttons pages"),
    };

    /// <summary>What a new PIN locks until the installer changes the list: what undoes a set-up at a tap.</summary>
    public const InstallerLockItem ByDefinition =
        InstallerLockItem.SteerWizard | InstallerLockItem.AutoSteer | InstallerLockItem.Roll | InstallerLockItem.Resets;

    /// <summary>Every bit a part has.</summary>
    public static InstallerLockItem Known { get; } = All.Aggregate(InstallerLockItem.None, (a, x) => a | x.Item);

    /// <summary>The PIN's length: digits only, so a tablet's number pad types it.</summary>
    public const int MinPinLength = 4, MaxPinLength = 8;

    /// <summary>
    /// The AutoSteer settings that are only how the guidance is shown (the light bar, the guidance bar's size, the nudge
    /// step, the XTE display filter: those saved with <c>SaveAutoSteerDisplaySettings</c>), set outside the AutoSteer page:
    /// never locked with it. Every other <c>autosteer.</c> setting is, a new one too, so a steering setting added later is
    /// not left open (<c>InstallerLockPageTests</c> holds this list to the settings table).
    /// </summary>
    public static IReadOnlySet<string> NotTheSteering { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "autosteer.refNudgeDistance", "autosteer.nudgeDistance", "autosteer.steerBarEnabled", "autosteer.lightbarEnabled",
        "autosteer.guidanceBarOn", "autosteer.cmPerPixel", "autosteer.xteFilterMinCm", "autosteer.xteFilterSeconds",
        "autosteer.lineWidth", "autosteer.nextGuidanceTime",
    };

    public static InstallerLockItemInfo? Find(string key) => All.FirstOrDefault(x => x.Key == key);

    public static InstallerLockItemInfo? Find(InstallerLockItem item) => All.FirstOrDefault(x => x.Item == item);

    /// <summary>A PIN the lock takes: <see cref="MinPinLength"/> to <see cref="MaxPinLength"/> digits 0 to 9.</summary>
    public static bool IsGoodPin(string? pin) =>
        pin is { Length: >= MinPinLength and <= MaxPinLength } && pin.All(c => c is >= '0' and <= '9');

    /// <summary>The parts named by these keys; a key no part has (a later build's) is left out.</summary>
    public static InstallerLockItem FromKeys(IEnumerable<string>? keys) =>
        (keys ?? Array.Empty<string>()).Aggregate(InstallerLockItem.None, (a, k) => a | (Find(k)?.Item ?? InstallerLockItem.None));

    /// <summary>The keys of these parts, in the page's order.</summary>
    public static IReadOnlyList<string> ToKeys(InstallerLockItem items) =>
        All.Where(x => (items & x.Item) != 0).Select(x => x.Key).ToList();

    /// <summary>
    /// The part a command belongs to, and whether it is a door: a command that changes what the part holds, or opens
    /// the way to change it, refused while the part is locked. A command of a part that is no door (closing the wizard,
    /// stopping a run, Free Drive, which changes no setting) is still taken: it only works once a door was opened, and
    /// it must never leave something running that can't be stopped. <see cref="InstallerLockItem.None"/> for any other
    /// command: AutoSteer on and off, the sections, the lines, loading a profile and the lock's own commands are never
    /// the lock's.
    /// </summary>
    public static (InstallerLockItem Item, bool Door) Owner(string cmd, string arg)
    {
        switch (cmd)
        {
            case "wizard.open": return (InstallerLockItem.SteerWizard, true);
            case "config.set": return OwnerOfSetting(SettingKey(arg));
            case "autosteer.sendSave":
            case "autosteer.zeroWas":
            case "autosteer.reset":
            case "smartwas.apply":
            case "linetune.start":
            case "linetune.accept":
                return (InstallerLockItem.AutoSteer, true);
            case "smartwas.start":
            case "smartwas.stop":
            case "smartwas.reset":
            case "linetune.stop":
            case "linetune.discard":
                return (InstallerLockItem.AutoSteer, false);
            case "roll.zeroCalibrate": return (InstallerLockItem.Roll, true);
            case "roll.turnRound": return (InstallerLockItem.Roll, arg is "start" or "second");
            case "app.resetSettings":
            case "profile.reset":
                return (InstallerLockItem.Resets, true);
            // A restore point put back or deleted is a reset to another set of settings (fork only, File › Restore
            // Settings); the installer's own setup is put back by anyone, and the restore service lets only the
            // installer (the PIN given) save or delete it.
            case "restore.apply":
            case "restore.delete":
                return arg == RestorePoints.RestorePoint.InstallerId ? (InstallerLockItem.None, false) : (InstallerLockItem.Resets, true);
            case "profile.configureVehicle": return (InstallerLockItem.Vehicle, true);
            case "profile.configureTool": return (InstallerLockItem.Tool, true);
            case "profile.new":
            case "profile.rename":
            case "profile.delete":
                return (InstallerLockItem.Profiles, true);
            case "extras.set":
            case "buttons.hide":
            case "buttons.quick":
                return (InstallerLockItem.ForkPages, true);
        }
        if (cmd.StartsWith("wizard.", StringComparison.Ordinal)) return (InstallerLockItem.SteerWizard, false);
        if (cmd.StartsWith("autosteer.freedrive.", StringComparison.Ordinal)) return (InstallerLockItem.AutoSteer, false);
        return (InstallerLockItem.None, false);
    }

    /// <summary>The setting a <c>config.set</c> names (<c>key:value</c>).</summary>
    public static string SettingKey(string arg)
    {
        int colon = arg.IndexOf(':');
        return colon < 0 ? arg : arg[..colon];
    }

    private static (InstallerLockItem, bool) OwnerOfSetting(string key)
    {
        if (key.StartsWith("autosteer.", StringComparison.Ordinal))
            return NotTheSteering.Contains(key) ? (InstallerLockItem.None, false) : (InstallerLockItem.AutoSteer, true);
        if (key.StartsWith("roll.", StringComparison.Ordinal)) return (InstallerLockItem.Roll, true);
        if (key.StartsWith("vehicle.", StringComparison.Ordinal) || key.StartsWith("gps.", StringComparison.Ordinal))
            return (InstallerLockItem.Vehicle, true);
        if (key.StartsWith("tool.", StringComparison.Ordinal) || key.StartsWith("uturn.", StringComparison.Ordinal)
            || key.StartsWith("machine.", StringComparison.Ordinal))
            return (InstallerLockItem.Tool, true);
        return (InstallerLockItem.None, false);
    }
}
