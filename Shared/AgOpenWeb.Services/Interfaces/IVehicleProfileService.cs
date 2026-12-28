// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Service for managing vehicle profiles (tractor + implement configurations).
/// Loads/saves directly to/from ConfigurationStore, bypassing intermediate DTOs.
/// Supports both JSON (primary) and legacy AgOpenGPS XML (import only) formats.
/// </summary>
public interface IVehicleProfileService
{
    /// <summary>
    /// Gets the directory where vehicle profiles are stored
    /// </summary>
    string VehiclesDirectory { get; }

    /// <summary>
    /// Gets a list of available vehicle profile names
    /// </summary>
    List<string> GetAvailableProfiles();

    /// <summary>
    /// Loads a vehicle profile by name directly into the ConfigurationStore.
    /// Tries JSON first, falls back to legacy XML.
    /// </summary>
    /// <param name="profileName">Profile name (filename without extension)</param>
    /// <param name="store">ConfigurationStore to populate</param>
    /// <returns>True if loaded successfully</returns>
    bool Load(string profileName, ConfigurationStore store);

    /// <summary>
    /// Whether the last <see cref="Load"/> read a combined file (a v1 profile or AgOpenGPS XML), which sets the tool
    /// and its sections too, not only the vehicle (fork only: the picker says where the tool settings in use are from
    /// when the tool profile does not read, Sourcery on fork #618).
    /// </summary>
    bool LastLoadCarriedTool { get; }

    /// <summary>
    /// Saves the current ConfigurationStore state as a JSON profile.
    /// </summary>
    /// <param name="profileName">Profile name</param>
    /// <param name="store">ConfigurationStore to save from</param>
    /// <returns>False when the profile's file was left as it is: a newer build's format (fork: Sourcery on fork #674).</returns>
    bool Save(string profileName, ConfigurationStore store);

    /// <summary>
    /// Creates a new profile with default values and saves it.
    /// Resets the given ConfigurationStore to defaults.
    /// </summary>
    /// <param name="profileName">Name for the new profile</param>
    /// <param name="store">ConfigurationStore to reset to defaults</param>
    void CreateDefaultProfile(string profileName, ConfigurationStore store);

    /// <summary>
    /// Rename an existing vehicle profile file. Returns false if the source
    /// is missing or the target already exists (case-only renames are
    /// allowed). Throws only on unexpected I/O failure. Active-profile
    /// pointer updates are the orchestrator's (ConfigurationService) job.
    /// </summary>
    bool Rename(string oldName, string newName);

    /// <summary>
    /// Delete a vehicle profile file. Returns false if the source is
    /// missing. Active-profile blocking is the orchestrator's job.
    /// </summary>
    bool Delete(string profileName);
}
