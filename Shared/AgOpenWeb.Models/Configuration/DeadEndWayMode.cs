// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// What AutoSteer does at a dead end, the end of a pass where no U-turn fits (GuidanceConfig.DeadEndWay;
/// fork only): a way through the headland to a pass still to do is looked for, forward only. The values
/// are saved in the profiles and sent on the wire: keep them.
/// </summary>
public enum DeadEndWayMode
{
    /// <summary>Nothing is looked for: AutoSteer goes off at the end of the pass, the operator turns by hand.</summary>
    Off = 0,

    /// <summary>The way is drawn and offered with a sound and two buttons; not taken, AutoSteer goes off at the end.</summary>
    Ask = 1,

    /// <summary>The way is driven when it fits, without asking.</summary>
    Drive = 2,
}
