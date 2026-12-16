// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Configuration parameters governing how 3D field map slopes blend with tractor wheel-track memory,
/// live IMU attitude, and regional fallback slopes across the predictive steering horizon.
/// </summary>
public sealed record MapPreviewBlendOptions
{
    /// <summary>
    /// Live slope error threshold (deg) below which a healthy map receives 100% of its nominal trust weight (default 1.25°).
    /// </summary>
    public double FullTrustSlopeErrorDeg { get; init; } = 1.25;

    /// <summary>
    /// Live slope error cutoff (deg) at or above which map preview trust immediately drops to 0.0,
    /// protecting the controller from wrong or outdated maps on the very first sample (default 2.50°).
    /// </summary>
    public double ZeroTrustSlopeErrorDeg { get; init; } = 2.50;

    /// <summary>
    /// Gaussian spatial length scale (m) over which the t=0 predictor-corrector anchor offset (liveTractor - map0)
    /// decays ahead of the tractor via exp(-(d/L)^2). Having zero derivative at d=0 preserves the exact upcoming
    /// 3D map slope rate near the tractor while reaching full unbiased global map slopes by ~5 m ahead (default 3.0 m).
    /// </summary>
    public double NearTractorAnchorDecayM { get; init; } = 3.0;

    /// <summary>
    /// Maximum magnitude of the t=0 predictor-corrector gradient anchor delta (tan(angle), default 0.10 ~= 5.7°).
    /// </summary>
    public double MaxAnchorGradientDelta { get; init; } = 0.10;

    /// <summary>
    /// Spatial decay length (m) toward the regional slope when operating without map coverage or beyond map edges (default 7.0 m).
    /// </summary>
    public double UnmappedDecayLengthM { get; init; } = 7.0;

    /// <summary>
    /// Off-track distance (m) from the tractor's recorded wheel track above which a corner-cutting trailing
    /// implement on a curve begins blending in the 3D field map slope under its own wheels (default 0.35 m).
    /// </summary>
    public double OffTrackMapBlendStartM { get; init; } = 0.35;

    /// <summary>
    /// Off-track distance span (m) over which corner-cutting trailing bodies blend toward the 3D field map (default 1.15 m).
    /// </summary>
    public double OffTrackMapBlendSpanM { get; init; } = 1.15;
}

/// <summary>
/// Precomputed per-cycle anchor state for zero-allocation 3D map slope lookahead across an MPC horizon.
/// </summary>
public readonly record struct MapPreviewCycleContext(
    double EffectiveMapTrust,
    double AnchorDeltaGe,
    double AnchorDeltaGn,
    double CurrentTractorE,
    double CurrentTractorN,
    double SinTractorHeading,
    double CosTractorHeading,
    double LiveTractorDzDe,
    double LiveTractorDzDn,
    double RegionalDzDe,
    double RegionalDzDn);

/// <summary>
/// Zero-allocation Phase 6 ("Map preview &amp; healing") slope preview resolver that smoothly fuses:
/// 1. 3D field elevation grid slopes ahead of the tractor and under off-tracking trailing implements,
/// 2. Recorded current-pass tractor wheel-track memory behind the tractor, and
/// 3. Live IMU attitude + regional slope decay across unmapped gaps or when a wrong map is rejected.
/// </summary>
public static class MapSlopePreview
{
    /// <summary>
    /// Computes the effective preview trust weight [0..1] from a <see cref="LiveMapCheckResult"/>,
    /// immediately clamping trust to zero if the map is unhealthy or instantaneous slope error exceeds cutoff.
    /// </summary>
    public static double ComputeEffectiveTrust(
        in LiveMapCheckResult mapCheck,
        MapPreviewBlendOptions? options = null)
    {
        if (!mapCheck.CanTrustMap || mapCheck.TrustWeight <= 0.0)
        {
            return 0.0;
        }

        double fullErr = options?.FullTrustSlopeErrorDeg ?? 1.25;
        double zeroErr = Math.Max(fullErr + 0.10, options?.ZeroTrustSlopeErrorDeg ?? 2.50);

        double err = mapCheck.SlopeErrorMagnitudeDeg;
        if (!double.IsFinite(err) || err >= zeroErr)
        {
            return 0.0;
        }

        double gate = err <= fullErr
            ? 1.0
            : (zeroErr - err) / (zeroErr - fullErr);

        return Math.Clamp(mapCheck.TrustWeight * gate, 0.0, 1.0);
    }

    /// <summary>
    /// Queries world-frame slope partial derivatives (dZ/dE, dZ/dN) and spatial coverage confidence [0..1]
    /// from any <see cref="ITerrainSurface"/> without heap allocations.
    /// </summary>
    public static bool TryQueryWorldGradient(
        ITerrainSurface? terrain,
        double easting,
        double northing,
        out double elevationM,
        out double dzDe,
        out double dzDn,
        out double coverageConfidence)
    {
        if (terrain is null || !double.IsFinite(easting) || !double.IsFinite(northing))
        {
            elevationM = 0.0;
            dzDe = 0.0;
            dzDn = 0.0;
            coverageConfidence = 0.0;
            return false;
        }

        if (terrain is ITerrainGridSurface gridSurface)
        {
            return gridSurface.TryGetWorldGradient(
                easting,
                northing,
                out elevationM,
                out dzDe,
                out dzDn,
                out coverageConfidence);
        }

        // Analytical / continuous terrain surface (e.g. simulator ground model): heading=0 gives direct E/N tangents
        var slopeNorth = terrain.GetSlopeAt(easting, northing, headingRad: 0.0);
        elevationM = slopeNorth.ElevationM;
        dzDe = -Math.Tan(slopeNorth.CrossSlopeRad);
        dzDn = Math.Tan(slopeNorth.GradeRad);
        coverageConfidence = 1.0;
        return true;
    }

    /// <summary>
    /// Builds the per-cycle predictor-corrector anchor context at the start of an MPC solve.
    /// </summary>
    public static MapPreviewCycleContext CreateCycleContext(
        ITerrainSurface? terrainMap,
        in LiveMapCheckResult mapCheck,
        double currentTractorE,
        double currentTractorN,
        double currentTractorHeadingRad,
        double liveTractorDzDe,
        double liveTractorDzDn,
        double regionalDzDe,
        double regionalDzDn,
        MapPreviewBlendOptions? options = null)
    {
        double trust = terrainMap is not null ? ComputeEffectiveTrust(in mapCheck, options) : 0.0;
        double deltaGe = 0.0;
        double deltaGn = 0.0;

        if (trust > 1e-4 &&
            TryQueryWorldGradient(
                terrainMap,
                currentTractorE,
                currentTractorN,
                out _,
                out double mapGe0,
                out double mapGn0,
                out double cov0) &&
            cov0 > 0.0)
        {
            double maxDelta = Math.Max(0.002, options?.MaxAnchorGradientDelta ?? 0.10);
            deltaGe = Math.Clamp((liveTractorDzDe - mapGe0) * cov0, -maxDelta, maxDelta);
            deltaGn = Math.Clamp((liveTractorDzDn - mapGn0) * cov0, -maxDelta, maxDelta);
        }

        return new MapPreviewCycleContext(
            trust,
            deltaGe,
            deltaGn,
            currentTractorE,
            currentTractorN,
            Math.Sin(currentTractorHeadingRad),
            Math.Cos(currentTractorHeadingRad),
            liveTractorDzDe,
            liveTractorDzDn,
            regionalDzDe,
            regionalDzDn);
    }

    /// <summary>
    /// Resolves world-frame slope partial derivatives (dZ/dE, dZ/dN) for the tractor along the prediction horizon,
    /// blending 3D field map lookahead smoothly with running unmapped decay across coverage boundaries.
    /// </summary>
    public static (double DzDe, double DzDn, bool UsedMap) ResolveTractorHorizonGradient(
        ITerrainSurface? terrainMap,
        in MapPreviewCycleContext ctx,
        double queryEasting,
        double queryNorthing,
        double stepDistanceM,
        ref double runningDzDe,
        ref double runningDzDn,
        MapPreviewBlendOptions? options = null)
    {
        double decayLen = Math.Max(1.0, options?.UnmappedDecayLengthM ?? 7.0);
        double stepDecay = stepDistanceM > 0.0 ? Math.Exp(-stepDistanceM / decayLen) : 1.0;

        runningDzDe = ctx.RegionalDzDe + (runningDzDe - ctx.RegionalDzDe) * stepDecay;
        runningDzDn = ctx.RegionalDzDn + (runningDzDn - ctx.RegionalDzDn) * stepDecay;

        if (ctx.EffectiveMapTrust <= 1e-4 || terrainMap is null)
        {
            return (runningDzDe, runningDzDn, false);
        }

        if (!TryQueryWorldGradient(
                terrainMap,
                queryEasting,
                queryNorthing,
                out _,
                out double mapGe,
                out double mapGn,
                out double covConf) ||
            covConf <= 1e-4)
        {
            return (runningDzDe, runningDzDn, false);
        }

        double aheadM = Math.Max(
            0.0,
            (queryEasting - ctx.CurrentTractorE) * ctx.SinTractorHeading +
            (queryNorthing - ctx.CurrentTractorN) * ctx.CosTractorHeading);

        double anchorDecayLen = Math.Max(0.25, options?.NearTractorAnchorDecayM ?? 3.0);
        double anchorRatio = aheadM / anchorDecayLen;
        double anchorFade = Math.Exp(-(anchorRatio * anchorRatio));
        double anchoredGe = mapGe + ctx.AnchorDeltaGe * anchorFade;
        double anchoredGn = mapGn + ctx.AnchorDeltaGn * anchorFade;

        double wMap = Math.Clamp(ctx.EffectiveMapTrust * covConf, 0.0, 1.0);
        runningDzDe = (1.0 - wMap) * runningDzDe + wMap * anchoredGe;
        runningDzDn = (1.0 - wMap) * runningDzDn + wMap * anchoredGn;

        return (runningDzDe, runningDzDn, wMap > 0.05);
    }

    /// <summary>
    /// Resolves world-frame slope partial derivatives (dZ/dE, dZ/dN) for a trailing axle (implement or tow-between tank),
    /// fusing current-pass wheel-track memory behind the tractor with 3D field map slopes for corner-cutting curves
    /// and for horizon steps ahead of the tractor's current position.
    /// </summary>
    public static (double DzDe, double DzDn, bool UsedTrackMemory, bool UsedMap) ResolveTrailingHorizonGradient(
        ITractorTrackMemory? trackMemory,
        ITerrainSurface? terrainMap,
        in MapPreviewCycleContext ctx,
        double queryEasting,
        double queryNorthing,
        double queryHeadingRad,
        double stepDistanceM,
        ref double runningDzDe,
        ref double runningDzDn,
        bool hasFallbackTrack,
        MapPreviewBlendOptions? options = null,
        double maxSearchRadiusM = 2.5,
        double maxTrailBufferM = 50.0)
    {
        double aheadOfTractorM = (queryEasting - ctx.CurrentTractorE) * ctx.SinTractorHeading +
                                 (queryNorthing - ctx.CurrentTractorN) * ctx.CosTractorHeading;

        // 1. Behind or right at the tractor's current rear axle: prefer live current-pass wheel-track memory
        if (trackMemory is not null && trackMemory.Count > 0 && aheadOfTractorM <= 0.35)
        {
            if (trackMemory.TryQueryAt(
                    queryEasting,
                    queryNorthing,
                    queryHeadingRad,
                    maxSearchRadiusM,
                    out var match,
                    maxTrailDistanceM: maxTrailBufferM,
                    currentPassOnly: true))
            {
                var (trackGe, trackGn) = match.InterpolatedSlope.ToWorldGradient(queryHeadingRad);
                if (aheadOfTractorM > -0.20)
                {
                    double alphaNear = Math.Clamp((aheadOfTractorM + 0.20) / 0.55, 0.0, 1.0);
                    trackGe = trackGe * (1.0 - alphaNear) + ctx.LiveTractorDzDe * alphaNear;
                    trackGn = trackGn * (1.0 - alphaNear) + ctx.LiveTractorDzDn * alphaNear;
                }

                bool usedMapOffTrack = false;
                double offStart = options?.OffTrackMapBlendStartM ?? 0.35;
                if (match.SpatialDistanceM > offStart &&
                    ctx.EffectiveMapTrust > 1e-4 &&
                    terrainMap is not null &&
                    TryQueryWorldGradient(
                        terrainMap,
                        queryEasting,
                        queryNorthing,
                        out _,
                        out double mapGeOff,
                        out double mapGnOff,
                        out double covOff) &&
                    covOff > 1e-4)
                {
                    double offSpan = Math.Max(0.20, options?.OffTrackMapBlendSpanM ?? 1.15);
                    double offFrac = Math.Clamp((match.SpatialDistanceM - offStart) / offSpan, 0.0, 0.85);
                    double wOffMap = offFrac * ctx.EffectiveMapTrust * covOff;
                    trackGe = (1.0 - wOffMap) * trackGe + wOffMap * mapGeOff;
                    trackGn = (1.0 - wOffMap) * trackGn + wOffMap * mapGnOff;
                    usedMapOffTrack = wOffMap > 0.05;
                }

                runningDzDe = trackGe;
                runningDzDn = trackGn;
                return (trackGe, trackGn, UsedTrackMemory: true, UsedMap: usedMapOffTrack);
            }
        }

        // 2. Ahead of tractor's current position (or before tractor track covers trailing tongue at engagement):
        //    Advance smooth unmapped decay, then blend with 3D terrain map if healthy and covered.
        if (aheadOfTractorM > 0.0 && hasFallbackTrack)
        {
            double decayLen = Math.Max(1.0, options?.UnmappedDecayLengthM ?? 7.0);
            double stepDecay = stepDistanceM > 0.0 ? Math.Exp(-stepDistanceM / decayLen) : 1.0;
            runningDzDe = ctx.RegionalDzDe + (runningDzDe - ctx.RegionalDzDe) * stepDecay;
            runningDzDn = ctx.RegionalDzDn + (runningDzDn - ctx.RegionalDzDn) * stepDecay;
        }

        if (ctx.EffectiveMapTrust > 1e-4 &&
            terrainMap is not null &&
            TryQueryWorldGradient(
                terrainMap,
                queryEasting,
                queryNorthing,
                out _,
                out double mapGe,
                out double mapGn,
                out double covConf) &&
            covConf > 1e-4)
        {
            double posAhead = Math.Max(0.0, aheadOfTractorM);
            double anchorDecayLen = Math.Max(0.25, options?.NearTractorAnchorDecayM ?? 3.0);
            double anchorRatio = posAhead / anchorDecayLen;
            double anchorFade = aheadOfTractorM >= -0.5 ? Math.Exp(-(anchorRatio * anchorRatio)) : 0.0;
            double anchoredGe = mapGe + ctx.AnchorDeltaGe * anchorFade;
            double anchoredGn = mapGn + ctx.AnchorDeltaGn * anchorFade;

            double wMap = Math.Clamp(ctx.EffectiveMapTrust * covConf, 0.0, 1.0);
            runningDzDe = (1.0 - wMap) * runningDzDe + wMap * anchoredGe;
            runningDzDn = (1.0 - wMap) * runningDzDn + wMap * anchoredGn;
            return (runningDzDe, runningDzDn, UsedTrackMemory: false, UsedMap: wMap > 0.05);
        }

        return (runningDzDe, runningDzDn, UsedTrackMemory: false, UsedMap: false);
    }
}
