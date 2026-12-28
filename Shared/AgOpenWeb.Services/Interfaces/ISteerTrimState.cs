// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// What the work switch says for the steering now (fork only; <c>SteerTrimService</c>): Smart WAS reads it on the PGN 253
/// receive thread to tell the tractor's readings from the implement's. One field, written by the host loop.
/// </summary>
public interface ISteerTrimState
{
    /// <summary>Whether a Smart WAS reading taken now is the tractor's, the implement's in work, or neither.</summary>
    SteerWork Work { get; }

    /// <summary>The angle added to the guidance's now, degrees (0 with the trim off or the implement lifted).</summary>
    double AppliedDeg { get; }
}
