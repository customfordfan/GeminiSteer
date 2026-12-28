// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// What one <see cref="IConfigurationService.SaveProfiles(string, string, ProfilesSaveOutcome)"/> wrote, filled in by
/// the save as it goes, so the caller that made it still has it when the save throws (a file refused, a subscriber of
/// the save's notice). One for each save: two saves never share it, whatever one does while the other runs. Fork only:
/// a caller that tells the operator a value was saved with the vehicle profile reads it (Sourcery on fork #674: the
/// tractor's roll zero card said "saved" over a newer build's file, and read what a later save left in properties
/// shared by every save).
/// </summary>
public sealed class ProfilesSaveOutcome
{
    /// <summary>
    /// The vehicle profile was not written: true from the save's start until the vehicle profile's own save says it was
    /// (a save that throws before that leaves it true), and true after it when the file is of a newer build's format,
    /// which this one never writes (it would drop what it does not read). The settings changed
    /// (<c>ConfigurationStore.HasUnsavedChanges</c>) stay so while it is true.
    /// </summary>
    public bool VehicleProfileNotSaved { get; set; }

    /// <summary>
    /// The save got through its saves (the vehicle profile's, the tool profile's and the AutoSteer settings'): an
    /// exception it threw after that came from a subscriber of the save's notice, with everything written but a vehicle
    /// profile of a newer build's format (<see cref="VehicleProfileNotSaved"/>).
    /// </summary>
    public bool ProfilesWritten { get; set; }
}
