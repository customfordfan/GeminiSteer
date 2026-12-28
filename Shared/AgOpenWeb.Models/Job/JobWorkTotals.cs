// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Job;

/// <summary>
/// What a job has done so far, as its pace keeps it (<c>JobPace</c>; fork only): the seconds of work, the ground
/// painted during them (m², painted once) and the seconds with at least one section on. One value, never changed
/// once made: <see cref="Job.Work"/> is replaced whole, so a thread that saves the job while another samples its
/// pace reads three numbers of the same sample.
/// </summary>
public sealed record JobWorkTotals(double WorkSeconds, double WorkPaintedSqM, double SectionsOnSeconds)
{
    /// <summary>A job with no work yet.</summary>
    public static readonly JobWorkTotals None = new(0, 0, 0);
}
