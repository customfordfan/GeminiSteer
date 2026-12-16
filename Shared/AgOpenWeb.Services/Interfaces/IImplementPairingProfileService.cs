// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Manages crash-safe persistence of learned passive implement steering profiles
/// per unique (Tractor Vehicle Profile + Implement Tool Profile) pairing.
/// </summary>
public interface IImplementPairingProfileService
{
    string PairingsDirectory { get; }

    bool Exists(string vehicleProfileName, string toolProfileName);

    ImplementPairingProfile LoadOrCreate(
        string vehicleProfileName,
        string toolProfileName,
        ImplementLinkageType linkageType);

    ImplementPairingProfile? TryLoad(
        string vehicleProfileName,
        string toolProfileName,
        ImplementLinkageType expectedLinkageType);

    void Save(ImplementPairingProfile profile);

    bool Delete(string vehicleProfileName, string toolProfileName);

    int DeleteAllForVehicle(string vehicleProfileName);

    int DeleteAllForTool(string toolProfileName);

    int RenameVehicle(string oldVehicleName, string newVehicleName);

    int RenameTool(string oldToolName, string newToolName);

    IReadOnlyList<ImplementPairingProfile> ListPairings();
}
