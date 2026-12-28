// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.Job;

/// <summary>
/// One work session against a <see cref="Models.Field"/>.
/// Owns coverage paint, section-log events, and per-session notes.
/// Persistent geometry (boundary, headland, tracks, flags, elevation)
/// stays on the parent <see cref="Models.Field"/>.
/// </summary>
public class Job
{
    /// <summary>The members of its job.json that this build does not read (a newer build's),
    /// written back as they were (FIELD_FILE_FORMATS.md).</summary>
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement>? UnknownProperties { get; set; }

    /// <summary>
    /// Stable identifier. Coverage and section-log files key off this on
    /// disk so renaming <see cref="TaskName"/> doesn't break references.
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Name of the parent field (folder name under FieldsRoot).
    /// </summary>
    public string FieldName { get; set; } = string.Empty;

    /// <summary>
    /// Operator-visible task label, default
    /// <c>YYYY-MM-DD_&lt;work_type&gt;[_&lt;vehicle_or_sim&gt;]</c>.
    /// Also used as the on-disk folder name under <c>jobs/</c>.
    /// User-editable.
    /// </summary>
    public string TaskName { get; set; } = string.Empty;

    /// <summary>
    /// Free-text work type (Decision #1). Suggested values come from
    /// <see cref="JobWorkTypeSuggestions"/> plus the distinct set of
    /// prior <c>WorkType</c> values across jobs.
    /// </summary>
    public string WorkType { get; set; } = string.Empty;

    /// <summary>
    /// Operator notes. Multi-line. The <c>[Use Last]</c> button on the
    /// New-Job form copies notes from the most recent job for this field.
    /// </summary>
    public string Notes { get; set; } = string.Empty;

    public DateTime StartedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// Set when the job is closed; cleared when resumed (Decision #3).
    /// </summary>
    public DateTime? EndedAt { get; set; }

    public DateTime LastOpenedAt { get; set; } = DateTime.Now;

    public JobStatus Status { get; set; } = JobStatus.InProgress;

    /// <summary>
    /// Distance the vehicle traveled while this job was active, in meters.
    /// Computed from the per-job section log on close.
    /// </summary>
    public double DistanceTraveledMeters { get; set; }

    /// <summary>
    /// Area painted by coverage during this job, in hectares.
    /// Computed from the per-job coverage on close.
    /// </summary>
    public double AreaWorkedHectares { get; set; }

    /// <summary>
    /// Number of U-turns executed during this job.
    /// </summary>
    public int UTurnCount { get; set; }

    private JobWorkTotals _work = JobWorkTotals.None;

    /// <summary>
    /// The job's work totals (<c>JobPace</c>), one object replaced whole. The host loop writes them at every
    /// sample of the pace while the coverage autosave writes job.json from a worker thread
    /// (<c>JobJsonService.Save</c>): as three properties written and read one by one, a save could keep the work
    /// time of one sample beside the painted ground of the next. Whoever needs more than one of the three takes
    /// this once. Not a member of job.json: the three numbers below are. Fork only.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public JobWorkTotals Work
    {
        get => Volatile.Read(ref _work);
        set => Volatile.Write(ref _work, value ?? JobWorkTotals.None);
    }

    /// <summary>
    /// Seconds of work in this job: time with the tractor moving on or near the field
    /// (<c>JobPace</c>), so the time left can be worked out at the job's own pace. Fork only.
    /// Set alone only where one thread has the job (reading it from disk, a test); the pace sets
    /// <see cref="Work"/>.
    /// </summary>
    public double WorkSeconds
    {
        get => Work.WorkSeconds;
        set => Work = Work with { WorkSeconds = value };
    }

    /// <summary>
    /// Ground painted during <see cref="WorkSeconds"/>, in square meters (painted once). Fork only.
    /// </summary>
    public double WorkPaintedSqM
    {
        get => Work.WorkPaintedSqM;
        set => Work = Work with { WorkPaintedSqM = value };
    }

    /// <summary>
    /// Seconds with at least one section on (applying) in this job, shown on the field card beside
    /// <see cref="WorkSeconds"/> (<c>JobPace</c>). Fork only.
    /// </summary>
    public double SectionsOnSeconds
    {
        get => Work.SectionsOnSeconds;
        set => Work = Work with { SectionsOnSeconds = value };
    }

    /// <summary>
    /// The vehicle and the chain of tools the job was worked with (#547), a copy of the loaded
    /// profiles kept up to date while the job is open; null for a job saved before it was kept.
    /// </summary>
    public JobRig? Rig { get; set; }
}
