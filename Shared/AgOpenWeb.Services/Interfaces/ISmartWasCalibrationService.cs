// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Smart WAS (Wheel Angle Sensor) automatic zero calibration.
/// Accumulates steer-angle samples while autosteer is engaged and the
/// vehicle is driving cleanly, then recommends a WAS offset based on
/// statistical analysis of the distribution.
///
/// Ported from upstream CSmartWAS.cs. Complementary to the manual
/// one-shot zero in WasCalibrationStepViewModel — operators may use
/// either workflow.
/// </summary>
public interface ISmartWasCalibrationService
{
    /// <summary>Begin accumulating samples (still gated by IsEngaged + speed + XTE). Fork: publishes the snapshot; while
    /// it already collects, changes nothing (Sourcery on fork #657).</summary>
    void Start();

    /// <summary>Pause accumulation. Existing samples and analysis are preserved. Fork: the samples still waiting for the
    /// path after them are left out, and the snapshot is published.</summary>
    void Stop();

    /// <summary>Clear the buffer and zero all analysis results.</summary>
    void Reset();

    /// <summary>
    /// Add a steer-angle sample (degrees) with the vehicle speed (m/s) and cross-track
    /// error (m) the caller holds for the same moment. Called from
    /// AutoSteerService.ProcessSteerData on the UDP receive thread. Internally gated:
    /// rejects unless IsCollecting and the sample passes the speed/XTE/angle/engaged
    /// thresholds. Fork: a sample that passes waits until the tractor has driven 10 m on, and is kept only when the
    /// tractor's path (<see cref="AddPosition"/>) was straight 10 m before it and after it.
    /// </summary>
    void AddSample(double steerAngleDegrees, double speedMps, double crossTrackErrorMeters);

    /// <summary>
    /// The pivot's position in the field's plane (m), once a fix, from the GPS cycle's thread
    /// (AutoSteerService.ProcessSimulatedPosition): the path the samples are judged straight on. A step over 1 m, or more
    /// than a second, since the last fix is a gap: the samples waiting are left out. So is a fix not
    /// <paramref name="measuredBy"/> (turned down by the fix checks for its quality or HDOP, moved by the RTK hold or the
    /// Offset Fix: Sourcery on fork #657; one turned down only for its corrections' age is measured by), and no sample is
    /// taken until a fix that is. With <paramref name="poorFix"/> (the fix itself turned down) the samples left out so are
    /// counted in <see cref="SmartWasSnapshot.NoFix"/>, otherwise as not straight (the path there is not seen: Sourcery
    /// on fork #660). Fork only.
    /// </summary>
    void AddPosition(double easting, double northing, bool measuredBy, bool poorFix = false);

    /// <summary>
    /// Takes the calibration to apply and starts again with no samples, in one step: true with its snapshot when it is
    /// valid and of the steering set-up in use (the vehicle and tool profiles, the WAS offset, counts per degree,
    /// Ackermann, Invert WAS), so a second Apply finds nothing, and Apply is offered again only with 200 samples taken
    /// with the new zero; false with nothing taken otherwise (one of another set-up is let go). Publishes the snapshot
    /// left. Fork (Sourcery on fork #657); upstream shifted the buffer by the offset (ApplyOffsetCorrection) and offered
    /// Apply again at once. With the readings told apart by the work switch (fork, 9 Dec 2026), the tractor's WAS zero
    /// valid is needed, and the implement's angle in work comes with it when that is valid too
    /// (<see cref="SmartWasSnapshot.HasValidTrim"/>, which is never true without the zero).
    /// </summary>
    bool TakeForApply(out SmartWasSnapshot taken);

    /// <summary>Atomic snapshot of the current analysis state for UI consumption.</summary>
    SmartWasSnapshot GetSnapshot();

    /// <summary>True if Start has been called and Stop hasn't.</summary>
    bool IsCollecting { get; }

    /// <summary>
    /// Fired on three threads, and on the one that changes the steering set-up (fork; Sourcery on fork #657), each time
    /// with the whole state as it is then:
    /// <list type="bullet">
    /// <item>the GPS cycle's thread (<see cref="AddPosition"/>): when readings are judged at a fix (the analysis is
    /// made again there), when readings are left out at a gap in the path (a step over 1 m, a second with no fix, a fix
    /// it may not measure by) or came while no path was seen, and when another steering set-up starts it again;</item>
    /// <item>the PGN 253 receive thread (<see cref="AddSample"/>): when a full queue lets a reading go, and when another
    /// steering set-up starts it again;</item>
    /// <item>the host loop: at Start, Stop, Reset and Apply (<see cref="TakeForApply"/>);</item>
    /// <item>the thread that changes the steering set-up (a profile loaded or another file under its name, the WAS
    /// offset, counts per degree, Ackermann, Invert WAS; the host loop): the readings and the calibration of the one
    /// before let go at once.</item>
    /// </list>
    /// Upstream fired it on the UDP receive thread after each analysis. Each subscriber is told on its own, and one that
    /// throws is written to the log and does not reach the thread that published. Snapshots can arrive out of order
    /// (each is published outside the service's lock): <see cref="SmartWasSnapshot.Version"/> tells the newer.
    /// Subscribers MUST marshal to the UI thread (the host loop) before mutating INPC properties. See PR #320 for the
    /// canonical reference on the cross-thread INPC hazard.
    /// </summary>
    event EventHandler<SmartWasSnapshot>? SnapshotChanged;
}

/// <summary>
/// Atomic results bundle. All values reflect the buffer state at the
/// moment GetSnapshot() (or SnapshotChanged) was produced.
/// </summary>
public readonly struct SmartWasSnapshot
{
    /// <summary>Grows with every snapshot the service makes (fork): one that arrives after a newer one is older (each
    /// is published outside the service's lock, from three threads) and is left.</summary>
    public long Version { get; init; }

    public bool IsCollecting { get; init; }
    public int SampleCount { get; init; }
    public double Mean { get; init; }
    public double Median { get; init; }
    public double StdDev { get; init; }

    /// <summary>Recommended WAS offset in degrees (sign already negated from median).</summary>
    public double RecommendedOffset { get; init; }

    /// <summary>0..100. Above 40 with |offset| &lt; 10° qualifies as a usable calibration.</summary>
    public double Confidence { get; init; }

    /// <summary>True when Confidence &gt; 40 and |RecommendedOffset| &lt; 10.</summary>
    public bool HasValidCalibration { get; init; }

    /// <summary>Samples left out since the last Apply or Reset because the tractor's path was not seen straight
    /// 10 m before and after them (fork): a bend, no path known before them, a gap in the fixes. In what
    /// <see cref="ISmartWasCalibrationService.TakeForApply"/> hands over, the samples still waiting for the path after
    /// them, which Apply lets go, are counted too.</summary>
    public int NotStraight { get; init; }

    /// <summary>Samples left out since the last Apply or Reset for the GPS fix (fork, 9 Dec 2026): they came, or were
    /// waiting for the path after them, while the fixes were ones it may not measure by (turned down by the fix checks
    /// for their quality or HDOP, moved by the RTK hold; the first fix after the Offset Fix changed too). Told apart from
    /// <see cref="NotStraight"/> so the panel says why a sample was left out.</summary>
    public int NoFix { get; init; }

    /// <summary>The share of the samples kept taken with a section on (0 to 1); NaN with none, or with no section
    /// control to ask (fork). Kept in the calibration record: the angle the wheels need to go straight changes with
    /// the implement's load.</summary>
    public double SectionOnShare { get; init; }

    /// <summary>The mean speed of the samples kept, m/s; NaN with none (fork).</summary>
    public double MeanSpeedMps { get; init; }

    /// <summary>The counts per degree of the steering set-up the samples were taken in, 0 with none (fork). What
    /// <see cref="ISmartWasCalibrationService.TakeForApply"/> hands over is turned into WAS counts by it: the set-up was
    /// checked to be the one in use in the same step (Sourcery on fork #657).</summary>
    public double CountsPerDegree { get; init; }

    /// <summary>The readings are told apart by the work switch (fork, 9 Dec 2026; Fork Extras › steerTrim on and the
    /// tool's work switch on): the lifted ones are the tractor's (<see cref="SampleCount"/>, the WAS zero), the ones in
    /// work the implement's (<see cref="WorkSampleCount"/>, its own angle in work).</summary>
    public bool Splits { get; init; }

    /// <summary>The implement's readings in work kept (fork).</summary>
    public int WorkSampleCount { get; init; }

    /// <summary>Their median and standard deviation, degrees (fork).</summary>
    public double WorkMedian { get; init; }
    public double WorkStdDev { get; init; }

    /// <summary>The implement's own angle in work, degrees (fork): the median in work less the tractor's median when the
    /// tractor's readings give a calibration (<see cref="HasValidCalibration"/>), else less nothing, shown against the WAS
    /// zero in use until they do. It is what Apply puts in Tool › Switches › Steer angle in work.</summary>
    public double RecommendedTrim { get; init; }

    /// <summary>0..100, as <see cref="Confidence"/>, for the readings in work (fork).</summary>
    public double TrimConfidence { get; init; }

    /// <summary>True when the tractor's zero is valid (<see cref="HasValidCalibration"/>: the angle is the difference of
    /// the two medians), <see cref="TrimConfidence"/> &gt; 40 and the angle is within what the tool's setting takes (fork;
    /// Sourcery on fork #662).</summary>
    public bool HasValidTrim { get; init; }

    /// <summary>Readings left out since the last Apply or Reset because the implement had just gone in or out of work
    /// (fork): for a few seconds the pull on the tractor is still changing. Also while the work switch said the other
    /// thing and was held, while the angle added was moving, and while the work switch was not heard.</summary>
    public int Settling { get; init; }
}
