// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Profile;

namespace AgOpenWeb.Services;

/// <summary>
/// Service for managing the unified configuration store.
/// Bridges between ConfigurationStore and persistence services.
/// VehicleProfileService loads/saves directly to/from ConfigurationStore.
/// </summary>
public class ConfigurationService(
    IVehicleProfileService profileService,
    IToolProfileService toolProfileService,
    ISettingsService settingsService,
    ConfigurationStore configStore,
    IImplementPairingProfileService? pairingProfileService = null) : IConfigurationService
{
    public ConfigurationStore Store => configStore;
    public IImplementPairingProfileService PairingProfiles { get; } =
        pairingProfileService ?? new ImplementPairingProfileService(
            string.IsNullOrWhiteSpace(profileService.VehiclesDirectory)
                ? string.Empty
                : Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(profileService.VehiclesDirectory)) ?? profileService.VehiclesDirectory,
                    "ImplementSteerPairings"));

    public string ProfilesDirectory => profileService.VehiclesDirectory;
    public string ToolsDirectory => toolProfileService.ToolsDirectory;
    public string PairingsDirectory => PairingProfiles.PairingsDirectory;

    public event EventHandler<string>? ProfileLoaded;
    public event EventHandler<string>? ProfileSaved;
    public event EventHandler<VehicleProfileRename>? VehicleProfileRenamed;

    /// <summary>
    /// Recovery summary from the most recent <see cref="LoadProfiles"/>, or
    /// <c>null</c> if nothing was damaged. The startup recovery prompt reads
    /// this once; the runtime picker drives its own prompt via
    /// <see cref="ProbeProfiles"/> instead.
    /// </summary>
    public ProfileLoadProbe? LastRecovery { get; private set; }

    /// <inheritdoc/>
    public bool LastToolProfileNotRead { get; private set; }

    /// <inheritdoc/>
    public bool LastToolSettingsFromVehicle { get; private set; }


    #region Profile Management

    public IReadOnlyList<string> GetAvailableProfiles()
    {
        return profileService.GetAvailableProfiles();
    }

    public IReadOnlyList<string> GetAvailableToolProfiles()
    {
        return toolProfileService.GetAvailableProfiles();
    }

    public string GetVehicleProfilePreview(string name)
    {
        // Active profile already lives in the store — no disk read.
        if (string.Equals(name, Store.ActiveVehicleProfileName, StringComparison.OrdinalIgnoreCase))
            return FormatVehicle(Store, PreviewIsMetric);
        // Non-active: read its file into a throwaway store (side-effect-free —
        // quarantineOnFailure:false so previewing a damaged profile doesn't move it).
        // Units are a display concern — take the authoritative AppSettings value, not
        // `temp` (which carries only the profile's own values).
        var temp = new ConfigurationStore();
        bool ok = VehicleProfileJsonService.Load(ProfilesDirectory, name, temp, out _, out _, quarantineOnFailure: false)
               || ProfileJsonServiceV1.Load(ProfilesDirectory, name, temp);
        return ok ? FormatVehicle(temp, PreviewIsMetric) : $"Vehicle profile '{name}'\n(file not found / unreadable)";
    }

    public string GetToolProfilePreview(string name)
    {
        if (string.Equals(name, Store.ActiveToolProfileName, StringComparison.OrdinalIgnoreCase))
            return FormatTool(Store, PreviewIsMetric);
        var temp = new ConfigurationStore();
        bool ok = ToolProfileJsonService.Load(ToolsDirectory, name, temp, out _, out _, quarantineOnFailure: false)
               || ProfileJsonServiceV1.Load(ProfilesDirectory, name, temp);
        return ok ? FormatTool(temp, PreviewIsMetric) : $"Tool profile '{name}'\n(file not found / unreadable)";
    }

    // Units for the profile previews follow the authoritative user setting
    // (AppSettings.IsMetric — the documented source of truth), NOT the device
    // store's flag. Store.IsMetric only re-syncs on a profile load/save, so on a
    // bare metric/imperial toggle it lags and the picker showed metres in imperial.
    private bool PreviewIsMetric => settingsService.Settings.IsMetric;

    /// <summary>
    /// A stored length (metres) rendered for display: "2.50 m" or "8.20 ft". These
    /// previews are the one place the host renders a measurement into a string the
    /// client prints verbatim, so the unit conversion has to happen here.
    /// </summary>
    private static string Len(double meters, bool isMetric) =>
        isMetric ? $"{meters:F2} m" : $"{UnitConversion.MetersToFeet(meters):F2} ft";

    private static string FormatVehicle(ConfigurationStore store, bool isMetric)
    {
        var v = store.Vehicle;
        return
            $"Type: {v.Type}\n" +
            $"Wheelbase: {Len(v.Wheelbase, isMetric)}\n" +
            $"Track width: {Len(v.TrackWidth, isMetric)}\n" +
            $"Antenna height: {Len(v.AntennaHeight, isMetric)}\n" +
            $"Antenna pivot: {Len(v.AntennaPivot, isMetric)}\n" +
            $"Antenna offset: {Len(v.AntennaOffset, isMetric)}\n" +
            $"Max steer angle: {v.MaxSteerAngle:F1}°";
    }

    private static string FormatTool(ConfigurationStore store, bool isMetric)
    {
        var t = store.Tool;
        string attach = AgOpenWeb.Models.Tool.RigGeometry.Mount(t) switch
        {
            AgOpenWeb.Models.Tool.ToolMount.FrontFixed => "Front fixed",
            AgOpenWeb.Models.Tool.ToolMount.RearFixed => "Rear fixed",
            AgOpenWeb.Models.Tool.ToolMount.TBT => "TBT",
            _ => "Trailing",
        };
        return
            // The sections' total, as guidance and coverage use; Tool.Width is a stored
            // default the section editor never updates (#345).
            $"Width: {Len(store.ActualToolWidth, isMetric)}\n" +
            $"Overlap: {Len(t.Overlap, isMetric)}\n" +
            $"Offset: {Len(t.Offset, isMetric)}\n" +
            $"Sections: {store.NumSections}\n" +
            $"Min coverage: {t.MinCoverage}%\n" +
            $"Attach: {attach}";
    }

    /// <summary>
    /// Convenience: load a vehicle and a tool profile that share the same
    /// name. The legacy single-profile callers and the same-name save
    /// pattern both flow through here.
    /// </summary>
    /// <summary>
    /// Load a vehicle profile and (independently) a tool profile. The
    /// picker dialog (#346) calls this with mismatched names.
    /// </summary>
    /// <summary>
    /// Read-only corruption probe of the v2 files behind a vehicle+tool pair,
    /// without mutating the store. The runtime picker calls this to decide
    /// whether to prompt before committing to a switch.
    /// </summary>
    public ProfileLoadProbe ProbeProfiles(string vehicleName, string toolName)
    {
        return new ProfileLoadProbe
        {
            Files = new[]
            {
                VehicleProfileJsonService.Probe(profileService.VehiclesDirectory, vehicleName),
                ToolProfileJsonService.Probe(toolProfileService.ToolsDirectory, toolName),
            },
        };
    }

    public bool LoadProfiles(string vehicleName, string toolName)
    {
        // Capture corruption status up-front (no mutation, no quarantine) so we
        // can record it for the startup recovery prompt after the load.
        var probe = ProbeProfiles(vehicleName, toolName);
        Store.ProfileMigrationNote = null;
        LastToolProfileNotRead = false;
        LastToolSettingsFromVehicle = false;

        // profileService.Load transparently recovers from the .bak
        // last-known-good copy when the primary v2 file is damaged.
        if (!profileService.Load(vehicleName, Store))
        {
            LastRecovery = probe.NeedsPrompt ? probe : null;
            return false;
        }

        // Tool side is best-effort: a matching tool file may not exist yet
        // (pre-#346 user, no migration run, fresh install with no tool yet).
        // Failure leaves the tool/sections sub-store as the v1 reader (or
        // CreateDefaultProfile path) populated it. Kept, for the picker to say so.
        LastToolProfileNotRead = !toolProfileService.Load(toolName, Store);
        LastToolSettingsFromVehicle = LastToolProfileNotRead && profileService.LastLoadCarriedTool;

        // A vehicle file from before the hitch moved to the vehicle loads with no hitch; a
        // format-2 tool loaded with it filled it in (HitchMigration). With no tool file to take it
        // from, the default.
        if (Store.VehicleHitchMissing) Store.Vehicle.HitchLength = 1.8;
        if (Store.VehicleThreePointHitchMissing) Store.Vehicle.ThreePointHitchLength = Store.Vehicle.HitchLength;
        Store.VehicleHitchMissing = Store.VehicleThreePointHitchMissing = false;

        LoadAutoSteerConfig(vehicleName);

        // IsMetric source-of-truth lives in AppSettings. A legacy profile
        // may have written into Store.IsMetric above; either it's a fresh
        // value (migrate to AppSettings) or AppSettings is authoritative
        // and the profile's value is overridden.
        ReconcileIsMetricAfterProfileLoad();

        Store.ActiveImplementPairingProfile = PairingProfiles.LoadOrCreate(
            Store.ActiveVehicleProfileName,
            Store.ActiveToolProfileName,
            ImplementLinkageTypeResolver.FromToolConfig(Store.Tool));

        Store.HasUnsavedChanges = false;

        LastRecovery = probe.NeedsPrompt ? probe : null;

        // Heal forward: if a primary file was damaged but recovered from its
        // backup, rewrite a fresh, healthy primary from the now-correct store
        // so the user isn't re-prompted on every subsequent load. (The damaged
        // primary was quarantined during the recovering read.)
        if (probe.AnyRecovered)
        {
            SaveProfiles(vehicleName, toolName);
        }
        // A tool converted to the hitch on the vehicle (format 3, HitchMigration) is saved at once
        // with its vehicle: a tool saved later without the vehicle's new hitch would move.
        else if (Store.ProfileMigrationNote != null)
        {
            SaveProfiles(vehicleName, toolName);
        }

        // Persist the active pair so the next startup restores the same
        // combo instead of falling through to LoadProfile(name) and pairing
        // the vehicle name with itself as the tool name.
        settingsService.Settings.LastUsedVehicleProfile = Store.ActiveVehicleProfileName;
        settingsService.Settings.LastUsedToolProfile = Store.ActiveToolProfileName;
        settingsService.Save();

        Store.OnProfileLoaded();
        ProfileLoaded?.Invoke(this, vehicleName);
        return true;
    }

    public void SaveProfiles(string vehicleName, string toolName) =>
        SaveProfiles(vehicleName, toolName, new ProfilesSaveOutcome());

    /// <inheritdoc/>
    public void SaveProfiles(string vehicleName, string toolName, ProfilesSaveOutcome outcome)
    {
        // fork: whether the vehicle profile was written is told to this save's caller: not until its save says so (a
        // save that throws before it, or leaves a newer build's file as it is, is no save), and so after it whatever the
        // tool profile's and the AutoSteer settings' saves do; in the caller's own object, never in one every save
        // shares (Sourcery on fork #674)
        outcome.VehicleProfileNotSaved = true;
        outcome.ProfilesWritten = false;
        bool vehicleWritten = profileService.Save(vehicleName, Store);
        outcome.VehicleProfileNotSaved = !vehicleWritten;
        toolProfileService.Save(toolName, Store);
        SaveAutoSteerConfig(vehicleName);

        var activeLinkage = ImplementLinkageTypeResolver.FromToolConfig(Store.Tool);
        if (Store.ActiveImplementPairingProfile is { } pairing)
        {
            if (pairing.LinkageType != activeLinkage)
            {
                pairing = ImplementPairingProfile.CreateDefault(vehicleName, toolName, activeLinkage);
                Store.ActiveImplementPairingProfile = pairing;
            }
            else
            {
                pairing.VehicleProfileName = ImplementPairingKey.NormalizeName(vehicleName);
                pairing.ToolProfileName = ImplementPairingKey.NormalizeName(toolName);
            }

            if (pairing.TrustedSampleCount > 0 || PairingProfiles.Exists(vehicleName, toolName))
            {
                PairingProfiles.Save(pairing);
            }
        }

        // past the saves: a throw from here on is a subscriber's of the notices below, not a file (Sourcery on fork #674)
        outcome.ProfilesWritten = true;
        // a vehicle profile not written leaves what was changed unsaved (Sourcery on fork #674)
        if (vehicleWritten) Store.HasUnsavedChanges = false;
        Store.OnProfileSaved();
        ProfileSaved?.Invoke(this, vehicleName);
    }

    public void SaveProfilesAs(string vehicleName, string toolName)
    {
        Store.ActiveVehicleProfileName = vehicleName;
        Store.ActiveVehicleProfilePath = Path.Combine(profileService.VehiclesDirectory, $"{vehicleName}.json");
        Store.ActiveToolProfileName = toolName;
        Store.ActiveToolProfilePath = Path.Combine(toolProfileService.ToolsDirectory, $"{toolName}.json");
        settingsService.Settings.LastUsedVehicleProfile = vehicleName;
        settingsService.Settings.LastUsedToolProfile = toolName;
        settingsService.Save();
        SaveProfiles(vehicleName, toolName);
    }

    public void CreateProfile(string name) => CreateProfile(name, vehicle: true, tool: true);

    public void CreateProfile(string name, bool vehicle, bool tool)
    {
        if (vehicle) profileService.CreateDefaultProfile(name, Store);
        if (tool) toolProfileService.CreateDefaultProfile(name, Store);
        Store.HasUnsavedChanges = false;
    }

    /// <summary>
    /// Rename a vehicle profile. If the renamed profile is the active one,
    /// the store's ActiveVehicleProfileName/Path and AppSettings.LastUsedVehicleProfile
    /// follow the rename so the active pointer survives. Returns false on
    /// collision / missing source. Throws on I/O failure.
    /// Fork: a name that is not a file in the profiles folder (a folder separator in it) is
    /// refused, and a rename whose AutoSteer file can't follow it is put back (Sourcery on fork
    /// #464): renamed without it, the profile loaded the defaults. The new name is held to what a
    /// screen lets a profile be called (<see cref="ProfileNames.WhyNot"/>: no <c>.AutoSteer</c> at
    /// its end, no <c>a/../b</c>), and the AutoSteer file's failure is thrown with what the disk
    /// said, the rename put back; when it can't be put back, the app follows the profile to its new
    /// name, so the active pointer and the disk agree, and the message says where the AutoSteer
    /// file stayed (Sourcery on fork #513).
    /// </summary>
    public bool RenameVehicleProfile(string oldName, string newName)
    {
        if (!InProfilesFolder(oldName) || ProfileNames.WhyNot(newName) != null || !InProfilesFolder(newName))
            return false;
        if (!profileService.Rename(oldName, newName))
            return false;
        try
        {
            MoveAutoSteerConfig(oldName, newName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool putBack;
            try { putBack = profileService.Rename(newName, oldName); }
            catch (Exception back) when (back is IOException or UnauthorizedAccessException) { putBack = false; }
            if (putBack)
                throw new IOException(
                    $"its AutoSteer settings could not be renamed with it ({ex.Message}), so it keeps its name", ex);
            FollowVehicleRename(oldName, newName);
            throw new IOException(
                $"it is now '{newName}', but its AutoSteer settings could not follow ({ex.Message}) and the rename " +
                $"could not be put back: they are still in '{oldName}.AutoSteer.json'", ex);
        }

        FollowVehicleRename(oldName, newName);
        try { PairingProfiles.RenameVehicle(oldName, newName); } catch { }
        return true;
    }

    /// <summary>The active pointer and the listeners follow a vehicle profile to its new name.</summary>
    private void FollowVehicleRename(string oldName, string newName)
    {
        if (string.Equals(Store.ActiveVehicleProfileName, oldName, StringComparison.OrdinalIgnoreCase))
        {
            Store.ActiveVehicleProfileName = newName;
            Store.ActiveVehicleProfilePath = Path.Combine(profileService.VehiclesDirectory, $"{newName}.json");
            settingsService.Settings.LastUsedVehicleProfile = newName;
            settingsService.Save();
        }
        VehicleProfileRenamed?.Invoke(this, new VehicleProfileRename(oldName, newName));
    }

    /// <summary>
    /// Rename a tool profile (see RenameVehicleProfile for active-pointer behavior).
    /// </summary>
    public bool RenameToolProfile(string oldName, string newName)
    {
        if (!toolProfileService.Rename(oldName, newName))
            return false;

        if (string.Equals(Store.ActiveToolProfileName, oldName, StringComparison.OrdinalIgnoreCase))
        {
            Store.ActiveToolProfileName = newName;
            Store.ActiveToolProfilePath = Path.Combine(toolProfileService.ToolsDirectory, $"{newName}.json");
            settingsService.Settings.LastUsedToolProfile = newName;
            settingsService.Save();
        }
        try { PairingProfiles.RenameTool(oldName, newName); } catch { }
        return true;
    }

    /// <summary>
    /// Delete a vehicle profile. The active vehicle profile cannot be
    /// deleted — returns false.
    /// </summary>
    public bool DeleteVehicleProfile(string name)
    {
        if (string.Equals(Store.ActiveVehicleProfileName, name, StringComparison.OrdinalIgnoreCase))
            return false;
        bool deleted = profileService.Delete(name);
        if (deleted) { try { PairingProfiles.DeleteAllForVehicle(name); } catch { } }
        return deleted;
    }

    /// <summary>
    /// Delete a tool profile. The active tool profile cannot be deleted.
    /// </summary>
    public bool DeleteToolProfile(string name)
    {
        if (string.Equals(Store.ActiveToolProfileName, name, StringComparison.OrdinalIgnoreCase))
            return false;
        bool deleted = toolProfileService.Delete(name);
        if (deleted) { try { PairingProfiles.DeleteAllForTool(name); } catch { } }
        return deleted;
    }

    public bool DeleteProfile(string name)
    {
        bool deleted = false;
        try
        {
            // Delete v2 vehicle JSON
            var jsonPath = Path.Combine(ProfilesDirectory, $"{name}.json");
            if (File.Exists(jsonPath)) { File.Delete(jsonPath); deleted = true; }

            // Delete v2 tool JSON (paired by name; rare to delete vehicle and
            // not its same-name tool — the picker dialog manages independent
            // delete for mismatched names).
            var toolPath = Path.Combine(ToolsDirectory, $"{name}.json");
            if (File.Exists(toolPath)) { File.Delete(toolPath); deleted = true; }

            // Legacy AOG XML (vehicle side only) and AutoSteer sidecar.
            var xmlPath = Path.Combine(ProfilesDirectory, $"{name}.XML");
            if (File.Exists(xmlPath)) { File.Delete(xmlPath); deleted = true; }

            var autoSteerPath = Path.Combine(ProfilesDirectory, $"{name}.AutoSteer.json");
            if (File.Exists(autoSteerPath)) File.Delete(autoSteerPath);
        }
        catch
        {
            return false;
        }
        return deleted;
    }

    /// <summary>
    /// One-time v1 → v2 split migration (#346). Triggered when the Tools/
    /// directory is empty but the Vehicles/ directory holds JSON profiles
    /// that lack <c>formatVersion: 2</c>. For each pre-v2 file, reads the
    /// combined v1 profile, writes the split v2 vehicle file (overwrite)
    /// and a same-named v2 tool file. Also pairs up
    /// AppSettings.LastUsedToolProfile = LastUsedVehicleProfile so the
    /// active pairing is preserved across the migration.
    /// </summary>
    /// <returns>true if any file was migrated.</returns>
    public bool MigrateV1ProfilesIfNeeded()
    {
        var existingTools = toolProfileService.GetAvailableProfiles();
        if (existingTools.Count > 0)
            return false; // assumed migrated

        var vehicleNames = profileService.GetAvailableProfiles();
        bool migrated = false;

        foreach (var name in vehicleNames)
        {
            var jsonPath = Path.Combine(profileService.VehiclesDirectory, $"{name}.json");
            if (!File.Exists(jsonPath))
                continue; // XML-only legacy profile — leaves it for next save to migrate

            var version = PeekFormatVersion(jsonPath);
            if (version >= 2)
                continue; // already split

            // Read v1 into an isolated temp store so we don't perturb the
            // app singleton during startup before the proper LoadProfile.
            var tempStore = new ConfigurationStore();
            if (!ProfileJsonServiceV1.Load(profileService.VehiclesDirectory, name, tempStore))
                continue;

            try
            {
                VehicleProfileJsonService.Save(profileService.VehiclesDirectory, name, tempStore);
                toolProfileService.Save(name, tempStore);
                migrated = true;
            }
            catch (Exception)
            {
                // Best-effort migration — leave the v1 file in place if
                // either side fails so the user can retry / file a bug.
            }
        }

        if (migrated && string.IsNullOrEmpty(settingsService.Settings.LastUsedToolProfile))
        {
            settingsService.Settings.LastUsedToolProfile = settingsService.Settings.LastUsedVehicleProfile;
            settingsService.Save();
        }

        return migrated;
    }

    /// <inheritdoc/>
    public AgOpenGpsImport ImportAgOpenGpsProfiles()
    {
        string? dataRoot = Path.GetDirectoryName(Path.GetFullPath(ProfilesDirectory));
        if (string.IsNullOrEmpty(dataRoot))
            return AgOpenGpsImport.None;
        var result = AgOpenGpsProfileImport.Run(dataRoot, ProfilesDirectory, toolProfileService, SaveAutoSteerConfig, Store);
        // A first start on AgOpenGPS's profiles: the tractor and implement AgOpenGPS saved last
        // are the pair in use, as they were there.
        if (result.Any && string.IsNullOrEmpty(settingsService.Settings.LastUsedVehicleProfile))
        {
            if (result.Vehicles.Count > 0) settingsService.Settings.LastUsedVehicleProfile = result.Vehicles[0];
            if (result.Tools.Count > 0) settingsService.Settings.LastUsedToolProfile = result.Tools[0];
            settingsService.Save();
        }
        return result;
    }

    private static bool IsAgOpenGpsFile(string? path) =>
        !string.IsNullOrEmpty(path) && string.Equals(Path.GetExtension(path), ".xml", StringComparison.OrdinalIgnoreCase);

    private static int? PeekFormatVersion(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            // JSON serializer used camelCase, so the property is "formatVersion".
            if (doc.RootElement.TryGetProperty("formatVersion", out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetInt32();
            return null;
        }
        catch
        {
            return null;
        }
    }

    public void ReloadCurrentProfile()
    {
        if (!string.IsNullOrEmpty(Store.ActiveVehicleProfileName))
        {
            LoadProfiles(
                Store.ActiveVehicleProfileName,
                string.IsNullOrEmpty(Store.ActiveToolProfileName)
                    ? Store.ActiveVehicleProfileName
                    : Store.ActiveToolProfileName);
        }
    }

    #endregion

    #region App Settings Management

    public void LoadAppSettings()
    {
        settingsService.Load();
        ApplyAppSettingsToStore(settingsService.Settings);
    }

    public void SaveAppSettings()
    {
        ApplyStoreToAppSettings(settingsService.Settings);
        settingsService.Save();
    }

    public bool TrySaveAppSettings()
    {
        ApplyStoreToAppSettings(settingsService.Settings);
        return settingsService.Save();
    }

    /// <summary>
    /// Reconcile the device-scoped <see cref="AppSettings.IsMetric"/> with
    /// whatever value a vehicle profile just wrote into the store. Called
    /// after a profile load so the source-of-truth move from
    /// vehicle-profile to AppSettings holds:
    ///
    ///  - If migration has not yet happened, the profile's value seeds
    ///    AppSettings (one-shot legacy fallback) and the migration latch
    ///    flips so subsequent profile loads can't drag the unit
    ///    preference around.
    ///  - If migration has already happened, AppSettings is authoritative
    ///    and re-asserted onto the store, overriding whatever the profile
    ///    file carried.
    ///
    /// Either way, on return the store and AppSettings agree.
    /// </summary>
    public void ReconcileIsMetricAfterProfileLoad()
    {
        var settings = settingsService.Settings;
        if (!settings.HasMigratedIsMetric)
        {
            settings.IsMetric = Store.IsMetric;
            settings.HasMigratedIsMetric = true;
            settingsService.Save();
        }
        else
        {
            Store.IsMetric = settings.IsMetric;
        }
    }

    #endregion

    #region AppSettings <-> Store Mapping

    /// <summary>
    /// Applies AppSettings to the ConfigurationStore
    /// </summary>
    private void ApplyAppSettingsToStore(AppSettings settings)
    {
        var store = Store;
        using var source = SettingSource.File(store, "The app's settings (appsettings.json)");

        // Display config (preferences only — window/camera/day-night/panel
        // STATE moved to PersistentAppState).
        store.Display.StartFullscreen = settings.StartFullscreen;
        store.Display.ImageryVisible = settings.ImageryVisible;
        store.Display.RollingWheels = settings.RollingWheels;
        store.Display.FieldCardOpacity = settings.FieldCardOpacity; // fork only
        store.ForkExtras.Off = ForkExtras.FromSaved(settings.ForkExtrasOff, settings.ForkExtrasOn); // fork only
        store.ForkExtras.HiddenButtons = BarButtons.FromKeys(settings.BarButtonsHidden);
        store.ForkExtras.QuickButtons = QuickButtons.FromKeys(settings.QuickButtons);
        store.Display.SvennArrowVisible = settings.SvennArrowVisible;
        store.Display.KeyboardEnabled = settings.KeyboardEnabled;
        store.Display.HeadlandDistanceVisible = settings.HeadlandDistanceVisible;
        store.Display.ExtraGuidelines = settings.ExtraGuidelines;
        store.Display.ExtraGuidelinesCount = settings.ExtraGuidelinesCount;
        store.Display.UiScale = settings.UiScale;
        store.Display.AutoTrack = settings.AutoTrack;
        store.Display.FieldTextureVisible = settings.FieldTextureVisible;
        if (!settings.HasMigratedTextureMoveable)
        {
            settings.FieldTextureMoveable = true;
            settings.HasMigratedTextureMoveable = true;
        }
        store.Display.FieldTextureMoveable = settings.FieldTextureMoveable;
        store.IsMetric = settings.IsMetric;
        store.Display.AutoSteerSound = settings.AutoSteerSound;
        store.Display.UTurnSound = settings.UTurnSound;
        store.Display.HydraulicSound = settings.HydraulicSound;
        store.Display.SectionsSound = settings.SectionsSound;
        store.Display.GridVisible = settings.GridVisible;
        store.Display.CompassVisible = settings.CompassVisible;
        store.Display.SpeedVisible = settings.SpeedVisible;
        store.Display.ElevationLogEnabled = settings.GroundLogEnabled;
        store.Display.PolygonsVisible = settings.PolygonsVisible;
        store.Display.SpeedometerVisible = settings.SpeedometerVisible;
        store.Display.LineSmoothEnabled = settings.LineSmoothEnabled;
        store.Display.DirectionMarkersVisible = settings.DirectionMarkersVisible;
        store.Display.SectionLinesVisible = settings.SectionLinesVisible;
        store.Display.UTurnButtonVisible = settings.UTurnButtonVisible;
        store.Display.LateralButtonVisible = settings.LateralButtonVisible;
        store.Display.HardwareMessagesEnabled = settings.HardwareMessagesEnabled;
        store.Display.DayStartHour = settings.DayStartHour;
        store.Display.NightStartHour = settings.NightStartHour;
        store.Display.FieldStatsOnMapVisible = settings.FieldStatsOnMapVisible;
        store.Display.GpsDetailOverlayVisible = settings.GpsDetailOverlayVisible;
        store.Display.DisplayResolutionMultiplier = settings.DisplayResolutionMultiplier;
        store.Display.AutoDayNight = settings.AutoDayNight;

        // Connection config
        store.Connections.NtripCasterHost = settings.NtripCasterIp;
        store.Connections.NtripCasterPort = settings.NtripCasterPort;
        store.Connections.NtripMountPoint = settings.NtripMountPoint;
        store.Connections.NtripUsername = settings.NtripUsername;
        store.Connections.NtripPassword = settings.NtripPassword;
        store.Connections.NtripAutoConnect = settings.NtripAutoConnect;
        store.Connections.AgShareServer = settings.AgShareServer;
        store.Connections.AgShareApiKey = settings.AgShareApiKey;
        store.Connections.AgShareEnabled = settings.AgShareEnabled;
        store.Connections.RtcmBroadcast = settings.RtcmBroadcast;
        store.Connections.ImplementGpsEnabled = settings.ImplementGpsEnabled;
        store.Connections.ImplementGpsAntennaHeight = settings.ImplementGpsAntennaHeight;
        store.Connections.ImplementGpsAntennaRight = settings.ImplementGpsAntennaRight;
        store.Connections.ImplementGpsAntennaBehindHitch = settings.ImplementGpsAntennaBehindHitch;
        store.Connections.ImplementGpsRollInvert = settings.ImplementGpsRollInvert;
        store.Connections.ImplementGpsRollZero = settings.ImplementGpsRollZero;
        store.Connections.ImplementGpsWorkSwitch = settings.ImplementGpsWorkSwitch;
        store.Connections.ImplementSteerEnabled = settings.ImplementSteerEnabled;
        store.Connections.SendCorrectedPosition = settings.SendCorrectedPosition;
        store.Connections.NtripEnabled = settings.NtripEnabled;
        store.Connections.NtripProfilePerField = settings.NtripProfilePerField;
        store.Connections.NtripModeNoticeShown = settings.NtripModeNoticeShown;
        store.Connections.GpsUpdateRate = settings.GpsUpdateRate;
        store.Connections.UseRtk = settings.UseRtk;
        store.Connections.IsGpsConfigured = settings.IsGpsConfigured;
        store.Connections.IsImuConfigured = settings.IsImuConfigured;
        store.Connections.IsAutoSteerConfigured = settings.IsAutoSteerConfigured;
        store.Connections.IsMachineConfigured = settings.IsMachineConfigured;

        // Hotkey bindings
        if (settings.HotkeyBindings.Count > 0)
        {
            store.Hotkeys.LoadFromDictionary(settings.HotkeyBindings);
        }

        // Simulator config — only the Enabled preference is config. The last
        // simulator POSITION is persistent state (PersistentAppState).
        store.Simulator.Enabled = settings.SimulatorEnabled;
    }

    /// <summary>
    /// Applies ConfigurationStore to AppSettings
    /// </summary>
    private void ApplyStoreToAppSettings(AppSettings settings)
    {
        var store = Store;

        // Display config (preferences only — window/camera/day-night/panel
        // STATE is persisted by PersistentStateService).
        settings.StartFullscreen = store.Display.StartFullscreen;
        settings.ImageryVisible = store.Display.ImageryVisible;
        settings.RollingWheels = store.Display.RollingWheels;
        settings.FieldCardOpacity = store.Display.FieldCardOpacity; // fork only
        settings.ForkExtrasOff = ForkExtras.ToSavedOff(store.ForkExtras.Off); // fork only
        settings.ForkExtrasOn = ForkExtras.ToSavedOn(store.ForkExtras.Off);
        settings.BarButtonsHidden = BarButtons.ToKeys(store.ForkExtras.HiddenButtons);
        settings.QuickButtons = QuickButtons.ToKeys(store.ForkExtras.QuickButtons);
        settings.SvennArrowVisible = store.Display.SvennArrowVisible;
        settings.KeyboardEnabled = store.Display.KeyboardEnabled;
        settings.HeadlandDistanceVisible = store.Display.HeadlandDistanceVisible;
        settings.ExtraGuidelines = store.Display.ExtraGuidelines;
        settings.ExtraGuidelinesCount = store.Display.ExtraGuidelinesCount;
        settings.UiScale = store.Display.UiScale;
        settings.AutoTrack = store.Display.AutoTrack;
        settings.FieldTextureVisible = store.Display.FieldTextureVisible;
        settings.FieldTextureMoveable = store.Display.FieldTextureMoveable;
        settings.IsMetric = store.IsMetric;
        settings.AutoSteerSound = store.Display.AutoSteerSound;
        settings.UTurnSound = store.Display.UTurnSound;
        settings.HydraulicSound = store.Display.HydraulicSound;
        settings.SectionsSound = store.Display.SectionsSound;
        settings.GridVisible = store.Display.GridVisible;
        settings.CompassVisible = store.Display.CompassVisible;
        settings.SpeedVisible = store.Display.SpeedVisible;
        settings.GroundLogEnabled = store.Display.ElevationLogEnabled;
        settings.PolygonsVisible = store.Display.PolygonsVisible;
        settings.SpeedometerVisible = store.Display.SpeedometerVisible;
        settings.LineSmoothEnabled = store.Display.LineSmoothEnabled;
        settings.DirectionMarkersVisible = store.Display.DirectionMarkersVisible;
        settings.SectionLinesVisible = store.Display.SectionLinesVisible;
        settings.UTurnButtonVisible = store.Display.UTurnButtonVisible;
        settings.LateralButtonVisible = store.Display.LateralButtonVisible;
        settings.HardwareMessagesEnabled = store.Display.HardwareMessagesEnabled;
        settings.DayStartHour = store.Display.DayStartHour;
        settings.NightStartHour = store.Display.NightStartHour;
        settings.FieldStatsOnMapVisible = store.Display.FieldStatsOnMapVisible;
        settings.GpsDetailOverlayVisible = store.Display.GpsDetailOverlayVisible;
        settings.DisplayResolutionMultiplier = store.Display.DisplayResolutionMultiplier;
        settings.AutoDayNight = store.Display.AutoDayNight;

        // Connection config
        settings.NtripCasterIp = store.Connections.NtripCasterHost;
        settings.NtripCasterPort = store.Connections.NtripCasterPort;
        settings.NtripMountPoint = store.Connections.NtripMountPoint;
        settings.NtripUsername = store.Connections.NtripUsername;
        settings.NtripPassword = store.Connections.NtripPassword;
        settings.NtripAutoConnect = store.Connections.NtripAutoConnect;
        settings.AgShareServer = store.Connections.AgShareServer;
        settings.AgShareApiKey = store.Connections.AgShareApiKey;
        settings.AgShareEnabled = store.Connections.AgShareEnabled;
        settings.RtcmBroadcast = store.Connections.RtcmBroadcast;
        settings.ImplementGpsEnabled = store.Connections.ImplementGpsEnabled;
        settings.ImplementGpsAntennaHeight = store.Connections.ImplementGpsAntennaHeight;
        settings.ImplementGpsAntennaRight = store.Connections.ImplementGpsAntennaRight;
        settings.ImplementGpsAntennaBehindHitch = store.Connections.ImplementGpsAntennaBehindHitch;
        settings.ImplementGpsRollInvert = store.Connections.ImplementGpsRollInvert;
        settings.ImplementGpsRollZero = store.Connections.ImplementGpsRollZero;
        settings.ImplementGpsWorkSwitch = store.Connections.ImplementGpsWorkSwitch;
        settings.ImplementSteerEnabled = store.Connections.ImplementSteerEnabled;
        settings.SendCorrectedPosition = store.Connections.SendCorrectedPosition;
        settings.NtripEnabled = store.Connections.NtripEnabled;
        settings.NtripProfilePerField = store.Connections.NtripProfilePerField;
        settings.NtripModeNoticeShown = store.Connections.NtripModeNoticeShown;
        settings.GpsUpdateRate = store.Connections.GpsUpdateRate;
        settings.UseRtk = store.Connections.UseRtk;
        settings.IsGpsConfigured = store.Connections.IsGpsConfigured;
        settings.IsImuConfigured = store.Connections.IsImuConfigured;
        settings.IsAutoSteerConfigured = store.Connections.IsAutoSteerConfigured;
        settings.IsMachineConfigured = store.Connections.IsMachineConfigured;

        // Simulator config — only the Enabled preference (position is state).
        settings.SimulatorEnabled = store.Simulator.Enabled;

        // Hotkey bindings
        settings.HotkeyBindings = store.Hotkeys.ToDictionary();

        // Active profile pair (#346)
        settings.LastUsedVehicleProfile = store.ActiveVehicleProfileName;
        settings.LastUsedToolProfile = store.ActiveToolProfileName;
    }

    #endregion

    #region AutoSteer Config Persistence

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Gets the path to the AutoSteer config JSON file for a profile.
    /// Stored as ProfileName.AutoSteer.json alongside the profile.
    /// </summary>
    private string GetAutoSteerConfigPath(string profileName)
    {
        return Path.Combine(ProfilesDirectory, $"{profileName}.AutoSteer.json");
    }

    /// <summary>
    /// The renamed vehicle's AutoSteer file goes with it (fork; Sourcery on fork #407): left under the
    /// old name, the renamed profile loaded with no AutoSteer file, the defaults (gains, Minimum To
    /// Move, the WAS zero and counts, the left / right values), at the next start or whenever it was
    /// loaded again. A file under the new name is an older profile's that was deleted (a profile's
    /// delete leaves its AutoSteer file, and the rename has made sure no profile has that name): the
    /// renamed profile's own takes its place, and with none of its own the old file is deleted, or
    /// the renamed profile would load that deleted profile's settings (Sourcery on fork #464). A
    /// rename by letter case alone too (Sourcery on fork #513): with no file under the old name, a
    /// file under the new one is another file, a deleted profile's on a disk that tells case apart
    /// (on one that does not, there is none, as it would be the old name's). Throws what the disk
    /// said when it refused: the caller puts the rename back.
    /// </summary>
    private void MoveAutoSteerConfig(string oldName, string newName)
    {
        var from = GetAutoSteerConfigPath(oldName);
        var to = GetAutoSteerConfigPath(newName);
        if (string.Equals(from, to, StringComparison.Ordinal))
            return;
        if (File.Exists(from))
            File.Move(from, to, overwrite: true);
        else if (File.Exists(to))
            File.Delete(to);
    }

    /// <summary>
    /// Is <paramref name="name"/> a profile in the profiles folder, not a path out of it (fork;
    /// Sourcery on fork #464)? The screens refuse such a name (<see cref="ProfileNames.WhyNot"/>);
    /// the service does not take one either, as a rename moves and overwrites files by it: a name
    /// with a folder separator in it is refused, <c>a/../b</c> too, whose path ends in the folder
    /// (Sourcery on fork #513).
    /// </summary>
    private bool InProfilesFolder(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".."
            || name.IndexOfAny(new[] { '/', '\\', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0)
            return false;
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProfilesDirectory));
            return string.Equals(Path.GetDirectoryName(Path.GetFullPath(GetAutoSteerConfigPath(name))), folder,
                StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false; // not a path at all
        }
    }

    /// <summary>
    /// Save AutoSteerConfig to JSON file alongside the profile.
    /// </summary>
    private void SaveAutoSteerConfig(string profileName) => SaveAutoSteerConfig(profileName, Store.AutoSteer);

    private void SaveAutoSteerConfig(string profileName, AutoSteerConfig config)
    {
        try
        {
            var path = GetAutoSteerConfigPath(profileName);
            var dto = config.ToDto();
            var json = JsonSerializer.Serialize(dto, JsonOptions);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save AutoSteer config: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public void SaveAutoSteerDisplaySettings()
    {
        try
        {
            var path = GetAutoSteerConfigPath(Store.ActiveVehicleProfileName);
            var a = Store.AutoSteer;
            var saved = File.Exists(path)
                ? JsonSerializer.Deserialize<AutoSteerConfigDto>(File.ReadAllText(path))
                : null;
            // No file yet: everything as it is now, as a profile save would write it.
            var dto = (saved ?? a.ToDto()) with
            {
                LineWidth = a.LineWidth,
                NudgeDistance = a.NudgeDistance,
                RefNudgeDistance = a.RefNudgeDistance,
                NextGuidanceTime = a.NextGuidanceTime,
                CmPerPixel = a.CmPerPixel,
                LightbarEnabled = a.LightbarEnabled,
                SteerBarEnabled = a.SteerBarEnabled,
                GuidanceBarOn = a.GuidanceBarOn,
                // Fork: the XTE display filter, beside the light bar's own.
                XteFilterMinCm = a.XteFilterMinCm,
                XteFilterSeconds = a.XteFilterSeconds,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(dto, JsonOptions));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save AutoSteer display settings: {ex.Message}");
        }
    }

    /// <summary>
    /// Load AutoSteerConfig from JSON file. If not found, keeps defaults.
    /// </summary>
    private void LoadAutoSteerConfig(string profileName)
    {
        try
        {
            var path = GetAutoSteerConfigPath(profileName);
            if (!File.Exists(path))
            {
                // A vehicle read from an AgOpenGPS settings file brought its own AutoSteer
                // settings (AgOpenGpsSettings.ApplyAutoSteer): keep them until the first save
                // writes the AutoSteer file. Otherwise there is none yet: the defaults.
                if (!IsAgOpenGpsFile(Store.ActiveVehicleProfilePath))
                    Store.AutoSteer.ResetToDefaults();
                return;
            }

            var json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize<AutoSteerConfigDto>(json);
            if (dto != null)
            {
                using var source = SettingSource.File(Store, $"AutoSteer settings of '{profileName}'");
                Store.AutoSteer.ApplyFromDto(dto);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load AutoSteer config: {ex.Message}");
            // On error, keep current values (or reset to defaults)
        }
    }

    #endregion
}
