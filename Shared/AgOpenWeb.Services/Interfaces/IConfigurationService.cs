// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Service for managing the unified configuration store.
/// Provides profile and app settings management with persistence.
/// Bridges to existing VehicleProfileService for AgOpenGPS XML compatibility.
/// </summary>
public interface IConfigurationService
{
    /// <summary>
    /// Gets the central configuration store
    /// </summary>
    ConfigurationStore Store { get; }

    /// <summary>
    /// Gets the directory where vehicle profiles are stored
    /// </summary>
    string ProfilesDirectory { get; }

    /// <summary>
    /// Gets the directory where tool profiles are stored (#346).
    /// </summary>
    string ToolsDirectory { get; }

    /// <summary>Gets the directory where per-(Vehicle, Tool) passive implement steering pairing profiles are stored.</summary>
    string PairingsDirectory { get; }

    /// <summary>Gets the service that persists per-(Vehicle, Tool) passive implement steering pairing profiles.</summary>
    IImplementPairingProfileService PairingProfiles { get; }

    #region Profile Management

    /// <summary>
    /// Gets a list of available vehicle profile names.
    /// </summary>
    IReadOnlyList<string> GetAvailableProfiles();

    /// <summary>
    /// Gets a list of available tool profile names (#346).
    /// </summary>
    IReadOnlyList<string> GetAvailableToolProfiles();

    /// <summary>
    /// A short multi-line summary of a vehicle profile (type, wheelbase, antenna, …)
    /// for the picker preview. The active profile reads the live store; others read
    /// their file side-effect-free. Used by the picker VM and the web-UI projector.
    /// </summary>
    string GetVehicleProfilePreview(string name);

    /// <summary>Tool-profile counterpart of <see cref="GetVehicleProfilePreview"/>.</summary>
    string GetToolProfilePreview(string name);

    /// <summary>
    /// Loads a vehicle profile and a tool profile by name (#346 split).
    /// Transparently recovers from each file's <c>.bak</c> last-known-good copy
    /// when the primary is damaged; <see cref="LastRecovery"/> reports whether
    /// a recovery occurred.
    /// </summary>
    bool LoadProfiles(string vehicleName, string toolName);

    /// <summary>
    /// Read-only corruption probe of a vehicle+tool pair (no store mutation, no
    /// quarantine). The picker calls this to decide whether to prompt the user
    /// before committing to a switch.
    /// </summary>
    ProfileLoadProbe ProbeProfiles(string vehicleName, string toolName);

    /// <summary>
    /// Recovery summary from the most recent <see cref="LoadProfiles"/>, or
    /// <c>null</c> if nothing was damaged.
    /// </summary>
    ProfileLoadProbe? LastRecovery { get; }

    /// <summary>
    /// Whether the most recent <see cref="LoadProfiles"/> could not read its tool profile. The tool is read
    /// best-effort, so the tool before it stays in the store, its name and its settings: asked for the tool already in
    /// use, the name alone does not tell (Sourcery on fork #618). False after a load whose vehicle did not read (the
    /// tool is not tried then).
    /// </summary>
    bool LastToolProfileNotRead { get; }

    /// <summary>
    /// Whether the tool settings in use after the most recent <see cref="LoadProfiles"/> are the vehicle profile's own:
    /// its tool profile did not read and the vehicle's file was a combined one (a v1 profile or AgOpenGPS XML), which
    /// set the tool and its sections as it was read. The store keeps the tool's name from before the load (Sourcery on
    /// fork #618: the picker said that tool's settings were kept).
    /// </summary>
    bool LastToolSettingsFromVehicle { get; }

    /// <summary>
    /// Saves the current ConfigurationStore to a vehicle profile and a
    /// tool profile (#346 split).
    /// </summary>
    void SaveProfiles(string vehicleName, string toolName);

    /// <summary>
    /// <see cref="SaveProfiles(string, string)"/>, telling <paramref name="outcome"/> what it wrote as it goes: whether
    /// the vehicle profile was written, and whether it got through its saves, so a throw still says which (one of a newer
    /// build's format is never written by this one, which would drop what it does not read). Fork only: a caller that
    /// tells the operator a value was saved with the vehicle profile saves with this (Sourcery on fork #674: the tractor's
    /// roll zero card said "saved" over such a file, and the zero was gone at the next start; read from properties every
    /// save shared, a save made while another ran could change the answer).
    /// </summary>
    void SaveProfiles(string vehicleName, string toolName, ProfilesSaveOutcome outcome);

    /// <summary>
    /// Saves the live settings under these names and makes them the active pair, so the
    /// next changes and saves go to them ("New" in the picker: save as). The profiles in
    /// use before keep what they last saved.
    /// </summary>
    void SaveProfilesAs(string vehicleName, string toolName);

    /// <summary>
    /// Saves the AutoSteer Display tab's settings (line width, nudge, next guidance, cm per
    /// pixel, the guidance bar) into the active vehicle's AutoSteer file at once, leaving the
    /// steering settings there as they were: those wait for Send+Save (#479).
    /// </summary>
    void SaveAutoSteerDisplaySettings();

    /// <summary>
    /// Creates a new profile with default values
    /// </summary>
    /// <param name="name">Profile name</param>
    void CreateProfile(string name);

    /// <summary>Create (or reset) only the vehicle or only the tool profile (#111).</summary>
    void CreateProfile(string name, bool vehicle, bool tool);

    /// <summary>
    /// Deletes a profile (vehicle JSON, paired tool JSON if any, legacy XML, AutoSteer sidecar).
    /// </summary>
    bool DeleteProfile(string name);

    /// <summary>
    /// Renames the vehicle profile. Updates the active pointer if the
    /// renamed profile is the active one. Returns false on collision /
    /// missing source, or a new name a profile can't have. Throws an
    /// <see cref="System.IO.IOException"/> saying what the disk refused (fork: its
    /// AutoSteer file's move too, Sourcery on fork #513).
    /// </summary>
    bool RenameVehicleProfile(string oldName, string newName);

    /// <summary>
    /// Renames the tool profile (see RenameVehicleProfile).
    /// </summary>
    bool RenameToolProfile(string oldName, string newName);

    /// <summary>
    /// Deletes a vehicle profile. Returns false if the profile is active.
    /// </summary>
    bool DeleteVehicleProfile(string name);

    /// <summary>
    /// Deletes a tool profile. Returns false if the profile is active.
    /// </summary>
    bool DeleteToolProfile(string name);

    /// <summary>
    /// Reloads the current profile, discarding unsaved changes
    /// </summary>
    void ReloadCurrentProfile();

    /// <summary>
    /// One-time v1 → v2 split migration of any pre-#346 combined profiles.
    /// No-op if Tools/ is non-empty.
    /// </summary>
    bool MigrateV1ProfilesIfNeeded();

    /// <summary>
    /// One-way import of AgOpenGPS 6.8.2+ profiles copied into the data folder
    /// (<c>VehicleProfiles</c>, <c>ToolProfiles</c>, <c>Environment</c>): each becomes an
    /// AgOpenWeb vehicle or tool profile unless one of that name exists, and the copied file is
    /// deleted. On a first start the newest pair becomes the one in use. Run after
    /// <see cref="MigrateV1ProfilesIfNeeded"/>.
    /// </summary>
    AgOpenGpsImport ImportAgOpenGpsProfiles();

    #endregion

    #region App Settings Management

    /// <summary>
    /// Loads application settings (window position, NTRIP, etc.)
    /// </summary>
    void LoadAppSettings();

    /// <summary>
    /// Saves application settings
    /// </summary>
    void SaveAppSettings();

    /// <summary>As <see cref="SaveAppSettings"/>, and says whether the settings file took them (false: the disk or the
    /// file refused, the reason in <c>save_error.txt</c> beside it). Fork only: a calibration that keeps a value tells
    /// the operator when it will be lost at the next start (the implement's roll zero by turning round; Sourcery on
    /// fork #651).</summary>
    bool TrySaveAppSettings();

    /// <summary>
    /// Reconcile <see cref="AppSettings.IsMetric"/> with the value a
    /// vehicle profile just wrote into the store. One-shot migration on
    /// first call; thereafter AppSettings is authoritative and the
    /// profile's value is overridden.
    /// </summary>
    void ReconcileIsMetricAfterProfileLoad();

    #endregion

    #region Events

    /// <summary>
    /// Raised when a profile is loaded
    /// </summary>
    event EventHandler<string>? ProfileLoaded;

    /// <summary>
    /// Raised when a profile save has run. The settings in use are as before it, so its subscribers (the section
    /// dimensions sent to the module, the profile's name on the screen, the machine kept in the job) read them, never
    /// whether a file was written: a vehicle profile of a newer build's format is left as it is and the tool profile
    /// and the AutoSteer settings are still saved, and a caller that tells the operator "saved" saves with a
    /// <see cref="ProfilesSaveOutcome"/> (fork; Sourcery on fork #674).
    /// </summary>
    event EventHandler<string>? ProfileSaved;

    /// <summary>
    /// Raised when a vehicle profile was renamed (its file moved, the active pointer followed): what is kept per
    /// vehicle beside the profile goes with it (the calibration history; fork only).
    /// </summary>
    event EventHandler<VehicleProfileRename>? VehicleProfileRenamed;

    #endregion
}

/// <summary>A vehicle profile's old and new name (<see cref="IConfigurationService.VehicleProfileRenamed"/>).</summary>
public sealed record VehicleProfileRename(string OldName, string NewName);
