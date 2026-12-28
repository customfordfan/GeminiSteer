// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;

namespace AgOpenWeb.Models.HandTests;

/// <summary>Why a hand test's setup holds off changing the field, line, U-turn skip or profiles now.</summary>
public enum HandTestHold
{
    /// <summary>Nothing holds it: it may change them.</summary>
    None,
    /// <summary>AutoSteer is on: what it steers by is not changed under it.</summary>
    AutoSteerOn,
    /// <summary>The app drives the steering otherwise: Free Drive, the steer wizard, or the simulator's Bench (the
    /// simulator driving the real steer module).</summary>
    SteeringDriven,
    /// <summary>A real tractor is moving: changed only standing still.</summary>
    Moving,
}

/// <summary>
/// The rules a hand test's setup follows that need no app (fork only, Docs/HAND_TESTS.md): when it may change
/// things, and whether the job open is the one it started. Pure; the setup runner (RemoteWiring) asks them on the
/// host loop.
/// </summary>
public static class HandTestSetupRules
{
    /// <summary>The fastest a real tractor may go while the setup changes its field, line, skip or profiles, km/h.</summary>
    public const double MaxSpeedKmh = 1.0;

    /// <summary>
    /// Whether the setup must hold off now: AutoSteer on, the steering driven otherwise (Free Drive, the steer wizard,
    /// Bench: <paramref name="steeringDriven"/>), or a real receiver's tractor faster than <see cref="MaxSpeedKmh"/>
    /// (the simulator's speed is the operator's to set). Asked before each change, not once: a field takes a while to
    /// open, and the test ends whenever the operator says.
    /// </summary>
    public static HandTestHold HoldFor(bool autoSteerOn, bool steeringDriven, bool simulatorOn, double speedKmh) =>
        autoSteerOn ? HandTestHold.AutoSteerOn
        : steeringDriven ? HandTestHold.SteeringDriven
        : !simulatorOn && speedKmh > MaxSpeedKmh ? HandTestHold.Moving
        : HandTestHold.None;

    /// <summary>The task name a test asks its new job by: the test and the second it was asked, so no other job has it.</summary>
    public static string NewJobName(int testId, DateTime now) =>
        string.Create(CultureInfo.InvariantCulture, $"Hand test {testId} {now:yyyy-MM-dd HH-mm-ss}");

    /// <summary>
    /// Whether <paramref name="job"/> is the one the setup asked for: in <paramref name="field"/>, not the job active
    /// before (<paramref name="before"/>), and by the name asked, or that name with the number the job service adds
    /// when a job of that name is there already (<c>_2</c>, <c>_3</c>...). Another job started in the field meanwhile,
    /// by a screen or by hand, is not it.
    /// </summary>
    public static bool IsTheJobAsked(AgOpenWeb.Models.Job.Job? job, string field, string nameAsked, Guid? before)
    {
        if (job is null || job.Id == before || nameAsked.Length == 0) return false;
        if (!string.Equals(job.FieldName, field, StringComparison.Ordinal)) return false;
        string name = job.TaskName ?? "";
        if (string.Equals(name, nameAsked, StringComparison.Ordinal)) return true;
        if (!name.StartsWith(nameAsked + "_", StringComparison.Ordinal)) return false;
        var number = name.AsSpan(nameAsked.Length + 1);
        if (number.Length == 0) return false;
        foreach (char c in number)
            if (c is < '0' or > '9') return false;
        return true;
    }
}
