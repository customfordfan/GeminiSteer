// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services.Implement;

/// <summary>What the implement board's WORK input is doing for the sections, for Network IO (fork only).</summary>
public enum ImplementWorkUse : byte
{
    /// <summary>The option is off: the work switch is the tractor module's.</summary>
    Off = 0,
    /// <summary>The option is on, but Tool › Switches › Work switch is off: nothing follows the input.</summary>
    ToolSwitchOff = 1,
    /// <summary>The input says in work.</summary>
    InWork = 2,
    /// <summary>The input says not in work (lifted).</summary>
    NotInWork = 3,
    /// <summary>Not in work because the input is not known: the board silent, or its firmware does not send it.</summary>
    NotKnown = 4,
}

/// <summary>
/// The implement board's WORK input in the place of the tractor module's work switch (fork only; Network IO ›
/// Implement GPS › <i>Its WORK input is the work switch</i>, off by default). A sensor on the implement, wired to the
/// implement's own board, says whether it is in work or lifted (a trailed drill: its wheels off the ground or on it),
/// and the board sends it with each sentence (<see cref="ImplementWorkInput"/>). With the option on that input feeds
/// the same function the tractor module's switch does (<c>ModuleCommunicationService.CheckWorkSwitch</c>, Tool ›
/// Switches: on or off, active low or high, the Auto or the manual sections), so the sections go on and off with
/// the implement itself. <b>An input that is not known is never "in work"</b>: with the board silent for
/// <see cref="SilentMs"/>, or a firmware that does not send the input, it reads as lifted, whatever the setting of
/// active low or high. Pure, for tests.
/// </summary>
public static class ImplementWorkSwitch
{
    /// <summary>With nothing heard from the board for this long the input is not known. A sentence with no position
    /// in it is the board heard: its receiver seeing no satellites does not take the implement out of work.</summary>
    public const long SilentMs = 2000;

    /// <summary>The level for <c>IModuleCommunicationService.WorkSwitchHigh</c>, which is "the input is open" (PGN 253's
    /// bit as the steer module sends it). Not known: the level that is not work for this setting.</summary>
    /// <param name="activeLow">Tool › Switches › Work switch: Active low (closed) = the input closed means work.</param>
    public static bool High(ImplementWorkInput input, bool activeLow) =>
        input == ImplementWorkInput.Unknown ? activeLow : input == ImplementWorkInput.Open;

    /// <summary>The input says in work (never when it is not known).</summary>
    public static bool InWork(ImplementWorkInput input, bool activeLow) => High(input, activeLow) != activeLow;

    /// <summary>What the card says.</summary>
    public static ImplementWorkUse Use(bool optionOn, bool toolSwitchOn, ImplementWorkInput input, bool activeLow) =>
        !optionOn ? ImplementWorkUse.Off
        : !toolSwitchOn ? ImplementWorkUse.ToolSwitchOff
        : input == ImplementWorkInput.Unknown ? ImplementWorkUse.NotKnown
        : InWork(input, activeLow) ? ImplementWorkUse.InWork : ImplementWorkUse.NotInWork;
}
