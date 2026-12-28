// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Storage;

namespace AgOpenWeb.Services.Profile;

/// <summary>
/// v2 vehicle profile serializer. Persists Vehicle config + Guidance + GPS +
/// roll. Tool config, Sections, Machine, U-Turn and Tram live in the parallel
/// <see cref="ToolProfileJsonService"/> (#346, #330).
/// </summary>
public static class VehicleProfileJsonService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static bool Exists(string vehiclesDirectory, string profileName)
        => File.Exists(GetJsonPath(vehiclesDirectory, profileName));

    /// <summary>Writes the profile; false when its file was left as it is (a newer build's format, which this build would
    /// cut down to what it reads; fork: told so the caller does not say "saved", Sourcery on fork #674).</summary>
    public static bool Save(string vehiclesDirectory, string profileName, ConfigurationStore store)
    {
        if (!Directory.Exists(vehiclesDirectory))
            Directory.CreateDirectory(vehiclesDirectory);

        // Atomic write + .bak last-known-good (see AtomicJsonFile): a crash
        // mid-write can never leave a truncated profile that loads as defaults.
        var path = GetJsonPath(vehiclesDirectory, profileName);
        // A profile from a newer build is left as it is: this build would drop what it doesn't read.
        if (HitchMigration.IsNewerFormat(path)) return false;
        AtomicJsonFile.WriteJson(path, ToDto(store), Options);
        return true;
    }

    public static bool Load(string vehiclesDirectory, string profileName, ConfigurationStore store)
        => Load(vehiclesDirectory, profileName, store, out _, out _);

    /// <summary>
    /// Load, transparently recovering from the <c>.bak</c> last-known-good copy
    /// if the primary file is damaged. <paramref name="outcome"/> reports how
    /// the file resolved so callers can surface a recovery prompt.
    /// </summary>
    public static bool Load(
        string vehiclesDirectory,
        string profileName,
        ConfigurationStore store,
        out LoadOutcome outcome,
        out DateTime? backupTimestamp,
        bool quarantineOnFailure = true)
    {
        var path = GetJsonPath(vehiclesDirectory, profileName);
        var result = AtomicJsonFile.Read<VehicleProfileDto>(path, Options, quarantineOnFailure: quarantineOnFailure);
        outcome = result.Outcome;
        backupTimestamp = result.BackupTimestamp;

        if (!result.Loaded || result.Value is null)
            return false;
        if (result.Value.FormatVersion < 2)
            return false; // pre-v2 file (parsed fine); legacy reader handles it

        ApplyDtoToStore(result.Value, profileName, path, store);
        return true;
    }

    /// <summary>
    /// Read-only corruption probe — no store mutation, no quarantine. Lets the
    /// UI decide whether to prompt before committing to a load.
    /// </summary>
    public static ProfileFileProbe Probe(string vehiclesDirectory, string profileName)
    {
        var path = GetJsonPath(vehiclesDirectory, profileName);
        var label = $"vehicle '{profileName}'";

        if (!File.Exists(path) && !File.Exists(path + AtomicJsonFile.BackupSuffix))
            return new ProfileFileProbe { Kind = ProfileKind.Vehicle, Label = label, Outcome = LoadOutcome.Missing };

        var result = AtomicJsonFile.Read<VehicleProfileDto>(path, Options, quarantineOnFailure: false);
        return new ProfileFileProbe
        {
            Kind = ProfileKind.Vehicle,
            Label = label,
            Outcome = result.Outcome,
            BackupTimestamp = result.BackupTimestamp,
        };
    }

    private static string GetJsonPath(string vehiclesDirectory, string profileName)
        => Path.Combine(vehiclesDirectory, $"{profileName}.json");

    // ── Store → DTO ────────────────────────────────────────────────────

    internal static VehicleProfileDto ToDto(ConfigurationStore store) => new()
    {
        FormatVersion = HitchMigration.CurrentFormatVersion,
        Vehicle = new VehicleDto
        {
            AntennaHeight = store.Vehicle.AntennaHeight,
            AntennaPivot = store.Vehicle.AntennaPivot,
            AntennaOffset = store.Vehicle.AntennaOffset,
            ImuPivot = store.Vehicle.ImuPivot,
            ImuHeight = store.Vehicle.ImuHeight,
            ImuOffset = store.Vehicle.ImuOffset,
            Wheelbase = store.Vehicle.Wheelbase,
            TrackWidth = store.Vehicle.TrackWidth,
            Type = (int)store.Vehicle.Type,
            MaxSteerAngle = store.Vehicle.MaxSteerAngle,
            MaxAngularVelocity = store.Vehicle.MaxAngularVelocity,
            HitchLength = store.Vehicle.HitchLength,
            ThreePointHitchLength = store.Vehicle.ThreePointHitchLength,
            FrontHitchLength = store.Vehicle.FrontHitchLength,
            HitchType = store.Vehicle.HitchType,
            Color = store.Vehicle.Color,
            DualWheels = store.Vehicle.DualWheels,
            FrontTyre = store.Vehicle.FrontTyre,
            RearTyre = store.Vehicle.RearTyre,
            CabWidth = store.Vehicle.CabWidth,
            CabLength = store.Vehicle.CabLength,
            CabBack = store.Vehicle.CabBack,
            ImportedPicture = store.Vehicle.ImportedPicture,
        },
        Guidance = new GuidanceDto
        {
            GoalPointLookAheadHold = store.Guidance.GoalPointLookAheadHold,
            GoalPointLookAheadMult = store.Guidance.GoalPointLookAheadMult,
            GoalPointAcquireFactor = store.Guidance.GoalPointAcquireFactor,
            StanleyDistanceErrorGain = store.Guidance.StanleyDistanceErrorGain,
            StanleyHeadingErrorGain = store.Guidance.StanleyHeadingErrorGain,
            StanleyIntegralGainAB = store.Guidance.StanleyIntegralGainAB,
            PurePursuitIntegralGain = store.Guidance.PurePursuitIntegralGain,
            IsPurePursuit = store.Guidance.IsPurePursuit,
            UTurnCompensation = store.Guidance.UTurnCompensation,
            MinLookAheadDistance = store.Guidance.MinLookAheadDistance,
            StanleyIntegralDistanceAwayTriggerAB = store.Guidance.StanleyIntegralDistanceAwayTriggerAB,
            IsAutoSelectRowEnabled = store.Guidance.IsAutoSelectRowEnabled,
            RowCaptureDistance = store.Guidance.RowCaptureDistance,
            RowCaptureHeadingDegrees = store.Guidance.RowCaptureHeadingDegrees,
        },
        Gps = new GpsDto
        {
            IsDualGps = store.Connections.IsDualGps,
            DualHeadingOffset = store.Connections.DualHeadingOffset,
            DualReverseDistance = store.Connections.DualReverseDistance,
            AutoDualFix = store.Connections.AutoDualFix,
            DualSwitchSpeed = store.Connections.DualSwitchSpeed,
            MinGpsStep = store.Connections.MinGpsStep,
            FixToFixDistance = store.Connections.FixToFixDistance,
            HeadingFusionWeight = store.Connections.HeadingFusionWeight,
            ReverseDetection = store.Connections.ReverseDetection,
            RtkLostAlarm = store.Connections.RtkLostAlarm,
            RtkLostAction = store.Connections.RtkLostAction,
            RtkHold = store.Connections.RtkHold,
        },
        Ahrs = new AhrsDto
        {
            RollZero = store.Ahrs.RollZero,
            RollFilter = store.Ahrs.RollFilter,
            IsRollInvert = store.Ahrs.IsRollInvert,
        },
        General = new GeneralDto
        {
            // IsMetric intentionally omitted: device-/user-scoped, lives
            // in AppSettings now. Kept as a nullable field on the DTO so
            // pre-migration profiles still parse; new writes elide it.
            IsMetric = null,
        },
    };

    // ── DTO → Store ────────────────────────────────────────────────────

    internal static void ApplyDtoToStore(VehicleProfileDto dto, string profileName, string filePath, ConfigurationStore store)
    {
        using var source = SettingSource.File(store, $"Vehicle profile '{profileName}'");
        // Vehicle
        store.Vehicle.Name = profileName;
        store.Vehicle.AntennaHeight = dto.Vehicle?.AntennaHeight ?? 3.0;
        store.Vehicle.AntennaPivot = dto.Vehicle?.AntennaPivot ?? 0.0;
        store.Vehicle.AntennaOffset = dto.Vehicle?.AntennaOffset ?? 0.0;
        store.Vehicle.ImuPivot = dto.Vehicle?.ImuPivot ?? 0.0;
        store.Vehicle.ImuHeight = dto.Vehicle?.ImuHeight ?? 0.0;
        store.Vehicle.ImuOffset = dto.Vehicle?.ImuOffset ?? 0.0;
        store.Vehicle.Wheelbase = dto.Vehicle?.Wheelbase ?? 2.5;
        store.Vehicle.TrackWidth = dto.Vehicle?.TrackWidth ?? 1.8;
        store.Vehicle.Type = (VehicleType)(dto.Vehicle?.Type ?? 0);
        store.Vehicle.MaxSteerAngle = dto.Vehicle?.MaxSteerAngle ?? 35.0;
        store.Vehicle.MaxAngularVelocity = dto.Vehicle?.MaxAngularVelocity ?? 35.0;
        // Not in this file: ConfigurationService.LoadProfiles seeds it from the legacy
        // Tool.HitchLength after the tool also loads (HitchMigration).
        store.VehicleHitchMissing = dto.Vehicle?.HitchLength is null;
        if (dto.Vehicle?.HitchLength is double hitch) store.Vehicle.HitchLength = hitch;
        // Format 3: the 3-point and front hitches. A format-2 vehicle had one hitch, the drawbar
        // pin: its 3-point starts there (filled in with it when the vehicle file had none).
        store.VehicleThreePointHitchMissing = dto.Vehicle?.ThreePointHitchLength is null && store.VehicleHitchMissing;
        if (!store.VehicleThreePointHitchMissing)
            store.Vehicle.ThreePointHitchLength = dto.Vehicle?.ThreePointHitchLength ?? store.Vehicle.HitchLength;
        store.Vehicle.FrontHitchLength = dto.Vehicle?.FrontHitchLength ?? 0.0;
        store.Vehicle.HitchType = dto.Vehicle?.HitchType ?? 0;
        store.Vehicle.Color = dto.Vehicle?.Color ?? VehicleConfig.DefaultColor;
        store.Vehicle.DualWheels = dto.Vehicle?.DualWheels ?? 0; // missing or not a choice = single
        store.Vehicle.FrontTyre = dto.Vehicle?.FrontTyre ?? ""; // missing or not a size = the picture's tyres
        store.Vehicle.RearTyre = dto.Vehicle?.RearTyre ?? "";
        store.Vehicle.CabWidth = dto.Vehicle?.CabWidth ?? 0; // missing = the picture's roof
        store.Vehicle.CabLength = dto.Vehicle?.CabLength ?? 0;
        store.Vehicle.CabBack = dto.Vehicle?.CabBack ?? 0;
        store.Vehicle.ImportedPicture = dto.Vehicle?.ImportedPicture ?? ""; // a pack the user imported, drawn in place of the app's own (fork only)

        // Guidance
        store.Guidance.IsPurePursuit = dto.Guidance?.IsPurePursuit ?? true;
        store.Guidance.GoalPointLookAheadHold = dto.Guidance?.GoalPointLookAheadHold ?? 4.0;
        store.Guidance.GoalPointLookAheadMult = dto.Guidance?.GoalPointLookAheadMult ?? 1.4;
        store.Guidance.GoalPointAcquireFactor = dto.Guidance?.GoalPointAcquireFactor ?? 0.9;
        store.Guidance.StanleyDistanceErrorGain = dto.Guidance?.StanleyDistanceErrorGain ?? 0.8;
        store.Guidance.StanleyHeadingErrorGain = dto.Guidance?.StanleyHeadingErrorGain ?? 1.0;
        store.Guidance.StanleyIntegralGainAB = dto.Guidance?.StanleyIntegralGainAB ?? 0.0;
        store.Guidance.PurePursuitIntegralGain = dto.Guidance?.PurePursuitIntegralGain ?? 0.0;
        store.Guidance.UTurnCompensation = dto.Guidance?.UTurnCompensation ?? 1.0;
        store.Guidance.MinLookAheadDistance = dto.Guidance?.MinLookAheadDistance ?? 2.0;
        store.Guidance.StanleyIntegralDistanceAwayTriggerAB = dto.Guidance?.StanleyIntegralDistanceAwayTriggerAB ?? 0.3;
        // SureTrack rows: picked by the tractor's place, and how near it must be (missing = off and the defaults).
        store.Guidance.IsAutoSelectRowEnabled = dto.Guidance?.IsAutoSelectRowEnabled ?? true;
        store.Guidance.RowCaptureDistance = dto.Guidance?.RowCaptureDistance ?? GuidanceConfig.DefaultRowCaptureDistance;
        store.Guidance.RowCaptureHeadingDegrees = dto.Guidance?.RowCaptureHeadingDegrees ?? GuidanceConfig.DefaultRowCaptureHeadingDegrees;

        // GPS / heading (AgOpenGPS keeps these per vehicle). Missing in profiles saved
        // before #112, when they weren't saved at all → defaults.
        var gps = dto.Gps;
        var dc = new ConnectionConfig();
        store.Connections.IsDualGps = gps?.IsDualGps ?? dc.IsDualGps;
        store.Connections.DualHeadingOffset = gps?.DualHeadingOffset ?? dc.DualHeadingOffset;
        store.Connections.DualReverseDistance = gps?.DualReverseDistance ?? dc.DualReverseDistance;
        store.Connections.AutoDualFix = gps?.AutoDualFix ?? dc.AutoDualFix;
        store.Connections.DualSwitchSpeed = gps?.DualSwitchSpeed ?? dc.DualSwitchSpeed;
        store.Connections.MinGpsStep = gps?.MinGpsStep ?? dc.MinGpsStep;
        store.Connections.FixToFixDistance = gps?.FixToFixDistance ?? dc.FixToFixDistance;
        store.Connections.HeadingFusionWeight = gps?.HeadingFusionWeight ?? dc.HeadingFusionWeight;
        store.Connections.ReverseDetection = gps?.ReverseDetection ?? dc.ReverseDetection;
        store.Connections.RtkLostAlarm = gps?.RtkLostAlarm ?? dc.RtkLostAlarm;
        store.Connections.RtkLostAction = gps?.RtkLostAction ?? dc.RtkLostAction;
        store.Connections.RtkHold = gps?.RtkHold ?? dc.RtkHold;

        // AHRS / Roll calibration (persisted with vehicle profile)
        var ahrs = dto.Ahrs;
        var da = new AhrsConfig();
        store.Ahrs.RollZero = ahrs?.RollZero ?? da.RollZero;
        store.Ahrs.RollFilter = ahrs?.RollFilter ?? da.RollFilter;
        store.Ahrs.IsRollInvert = ahrs?.IsRollInvert ?? da.IsRollInvert;

        // General — IsMetric used to live here; it now lives in AppSettings.
        // Apply only if the legacy field is present in the file;
        // ReconcileIsMetricAfterProfileLoad post-load decides whether the
        // value sticks (one-shot migration) or AppSettings overrides it
        // (post-migration).
        if (dto.General?.IsMetric is bool legacyIsMetric)
            store.IsMetric = legacyIsMetric;

        // Profile metadata
        store.ActiveVehicleProfileName = profileName;
        store.ActiveVehicleProfilePath = filePath;
    }

    // ── DTOs ───────────────────────────────────────────────────────────

    internal class VehicleProfileDto
    {
        public int FormatVersion { get; set; }
        public VehicleDto? Vehicle { get; set; }
        public GuidanceDto? Guidance { get; set; }
        public GpsDto? Gps { get; set; }
        public AhrsDto? Ahrs { get; set; }
        public GeneralDto? General { get; set; }
    }

    internal class VehicleDto
    {
        public double AntennaHeight { get; set; }
        public double AntennaPivot { get; set; }
        public double AntennaOffset { get; set; }
        public double ImuPivot { get; set; }
        public double ImuHeight { get; set; }
        public double ImuOffset { get; set; }
        public double Wheelbase { get; set; }
        public double TrackWidth { get; set; }
        public int Type { get; set; }
        public double MaxSteerAngle { get; set; }
        public double MaxAngularVelocity { get; set; }
        // Nullable so a pre-split profile (no hitchLength) is detectable for one-way
        // migration from the legacy Tool.HitchLength (see ConfigurationService.LoadProfiles).
        public double? HitchLength { get; set; }
        /// <summary>Format 3: the rear 3-point hitch (centre of the lower links) behind the axle.</summary>
        public double? ThreePointHitchLength { get; set; }
        /// <summary>Format 3: the front 3-point hitch ahead of the axle; 0 = none.</summary>
        public double? FrontHitchLength { get; set; }
        public int HitchType { get; set; }
        /// <summary>The vehicle's colour on the map, 0xRRGGBB; missing = white (the picture as drawn).</summary>
        public uint? Color { get; set; }
        /// <summary>Dual wheels on the map: 0 single, 1 on the drive axle, 2 on both; missing = single (fork only).</summary>
        public int? DualWheels { get; set; }
        /// <summary>
        /// The vehicle's front and rear tyres as written on them ("540/65R38"): a tractor's front and rear, a combine's
        /// drive (front) and steering (rear) wheels, an articulated tractor's front and rear half; missing = the
        /// picture's (fork only).
        /// </summary>
        public string? FrontTyre { get; set; }
        public string? RearTyre { get; set; }
        /// <summary>The tractor's cab roof on the map: width, length, back edge ahead of the rear axle (m); missing = the picture's (fork only).</summary>
        public double? CabWidth { get; set; }
        public double? CabLength { get; set; }
        public double? CabBack { get; set; }
        public string? ImportedPicture { get; set; }
    }

    internal class GuidanceDto
    {
        public double GoalPointLookAheadHold { get; set; }
        public double GoalPointLookAheadMult { get; set; }
        public double GoalPointAcquireFactor { get; set; }
        public double StanleyDistanceErrorGain { get; set; }
        public double StanleyHeadingErrorGain { get; set; }
        public double StanleyIntegralGainAB { get; set; }
        public double PurePursuitIntegralGain { get; set; }
        public bool IsPurePursuit { get; set; }
        public double UTurnCompensation { get; set; }
        public double? MinLookAheadDistance { get; set; }
        public double? StanleyIntegralDistanceAwayTriggerAB { get; set; }
        public bool? IsAutoSelectRowEnabled { get; set; }
        public double? RowCaptureDistance { get; set; }
        public double? RowCaptureHeadingDegrees { get; set; }
    }

    internal class GpsDto
    {
        public bool? IsDualGps { get; set; }
        public double? DualHeadingOffset { get; set; }
        public double? DualReverseDistance { get; set; }
        public bool? AutoDualFix { get; set; }
        public double? DualSwitchSpeed { get; set; }   // km/h
        public double? MinGpsStep { get; set; }        // m
        public double? FixToFixDistance { get; set; }  // m
        public double? HeadingFusionWeight { get; set; } // GPS share 0–1
        public bool? ReverseDetection { get; set; }
        public bool? RtkLostAlarm { get; set; }
        public int? RtkLostAction { get; set; }
        public bool? RtkHold { get; set; } // fork only
    }

    internal class AhrsDto
    {
        public double? RollZero { get; set; }
        public double? RollFilter { get; set; }
        public bool? IsRollInvert { get; set; }
    }

    internal class GeneralDto
    {
        /// <summary>
        /// Nullable so writers can elide it for new profiles and readers
        /// can detect "field absent" vs "field present with value false".
        /// On load, a non-null value seeds AppSettings via the one-shot
        /// migration in
        /// <see cref="IConfigurationService.ReconcileIsMetricAfterProfileLoad"/>.
        /// </summary>
        public bool? IsMetric { get; set; }
    }
}
