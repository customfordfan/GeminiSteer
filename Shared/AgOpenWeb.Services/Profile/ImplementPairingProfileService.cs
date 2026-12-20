// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Profile;

/// <summary>
/// Crash-safe JSON persistence for per-tractor-implement learned steering and slip profiles,
/// stored in a dedicated <c>ImplementSteerPairings/</c> directory so <c>Vehicles/</c> and
/// <c>Tools/</c> pickers never list pairing files.
/// <para>
/// Thread ownership: thread-safe persistence service synchronized by an internal lock;
/// called on the host-loop thread during profile load, save, rename, and delete operations
/// and never accessed directly on the real-time GPS or 100 Hz control threads.
/// </para>
/// </summary>
public sealed class ImplementPairingProfileService : IImplementPairingProfileService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger<ImplementPairingProfileService> _logger;
    private readonly object _gate = new();

    public string PairingsDirectory { get; }

    public ImplementPairingProfileService(ILogger<ImplementPairingProfileService> logger)
        : this(DefaultPairingsDirectory(), logger)
    {
    }

    public ImplementPairingProfileService(string pairingsDirectory)
        : this(pairingsDirectory, NullLogger<ImplementPairingProfileService>.Instance)
    {
    }

    private ImplementPairingProfileService(
        string pairingsDirectory,
        ILogger<ImplementPairingProfileService> logger)
    {
        _logger = logger ?? NullLogger<ImplementPairingProfileService>.Instance;
        PairingsDirectory = string.IsNullOrWhiteSpace(pairingsDirectory)
            ? DefaultPairingsDirectory()
            : pairingsDirectory;
    }

    private static string DefaultPairingsDirectory() =>
        Path.Combine(AppDataRoot.Documents, "ImplementSteerPairings");

    public bool Exists(string vehicleProfileName, string toolProfileName)
    {
        lock (_gate)
        {
            string path = GetFilePath(vehicleProfileName, toolProfileName);
            return File.Exists(path) || File.Exists(path + AtomicJsonFile.BackupSuffix);
        }
    }

    public ImplementPairingProfile LoadOrCreate(
        string vehicleProfileName,
        string toolProfileName,
        ImplementLinkageType linkageType)
    {
        return TryLoad(vehicleProfileName, toolProfileName, linkageType)
            ?? ImplementPairingProfile.CreateDefault(vehicleProfileName, toolProfileName, linkageType);
    }

    public ImplementPairingProfile? TryLoad(
        string vehicleProfileName,
        string toolProfileName,
        ImplementLinkageType expectedLinkageType)
    {
        string vNorm = ImplementPairingKey.NormalizeName(vehicleProfileName);
        string tNorm = ImplementPairingKey.NormalizeName(toolProfileName);

        lock (_gate)
        {
            string path = GetFilePath(vNorm, tNorm);
            var result = AtomicJsonFile.Read<ImplementPairingProfile>(
                path,
                JsonOptions,
                validate: dto => IsValidPairing(dto, vNorm, tNorm),
                quarantineOnFailure: true);

            if (!result.Loaded || result.Value is null)
            {
                return null;
            }

            if (result.Recovered)
            {
                _logger.LogWarning(
                    "Recovered implement pairing profile '{Vehicle}' + '{Tool}' from backup",
                    vNorm,
                    tNorm);
                if (!IsNewerFormat(path))
                {
                    try { AtomicJsonFile.WriteJson(path, result.Value, JsonOptions); } catch { }
                }
            }

            if (result.Value.LinkageType != expectedLinkageType)
            {
                _logger.LogInformation(
                    "Linkage type changed for '{Vehicle}' + '{Tool}' ({Old} -> {New}); resetting learned slip state",
                    vNorm,
                    tNorm,
                    result.Value.LinkageType,
                    expectedLinkageType);
                return ImplementPairingProfile.CreateDefault(vNorm, tNorm, expectedLinkageType);
            }

            return result.Value;
        }
    }

    public void Save(ImplementPairingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        string vNorm = ImplementPairingKey.NormalizeName(profile.VehicleProfileName);
        string tNorm = ImplementPairingKey.NormalizeName(profile.ToolProfileName);
        profile.VehicleProfileName = vNorm;
        profile.ToolProfileName = tNorm;
        profile.FormatVersion = ImplementPairingProfile.CurrentFormatVersion;
        profile.LastUpdatedUtc = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            if (!Directory.Exists(PairingsDirectory))
            {
                Directory.CreateDirectory(PairingsDirectory);
            }

            string path = GetFilePath(vNorm, tNorm);
            if (IsNewerFormat(path))
            {
                return;
            }

            AtomicJsonFile.WriteJson(path, profile, JsonOptions);
        }
    }

    public bool Delete(string vehicleProfileName, string toolProfileName)
    {
        lock (_gate)
        {
            string path = GetFilePath(vehicleProfileName, toolProfileName);
            return DeletePrimaryAndBackup(path);
        }
    }

    public int DeleteAllForVehicle(string vehicleProfileName)
    {
        string target = ImplementPairingKey.NormalizeName(vehicleProfileName);
        return DeleteByPredicate(p => string.Equals(
            ImplementPairingKey.NormalizeName(p.VehicleProfileName),
            target,
            StringComparison.OrdinalIgnoreCase));
    }

    public int DeleteAllForTool(string toolProfileName)
    {
        string target = ImplementPairingKey.NormalizeName(toolProfileName);
        return DeleteByPredicate(p => string.Equals(
            ImplementPairingKey.NormalizeName(p.ToolProfileName),
            target,
            StringComparison.OrdinalIgnoreCase));
    }

    public int RenameVehicle(string oldVehicleName, string newVehicleName)
    {
        string oldNorm = ImplementPairingKey.NormalizeName(oldVehicleName);
        string newNorm = ImplementPairingKey.NormalizeName(newVehicleName);
        if (string.Equals(oldNorm, newNorm, StringComparison.Ordinal))
        {
            return 0;
        }

        return RenameMatching(
            p => string.Equals(ImplementPairingKey.NormalizeName(p.VehicleProfileName), oldNorm, StringComparison.OrdinalIgnoreCase),
            p => p.VehicleProfileName = newNorm);
    }

    public int RenameTool(string oldToolName, string newToolName)
    {
        string oldNorm = ImplementPairingKey.NormalizeName(oldToolName);
        string newNorm = ImplementPairingKey.NormalizeName(newToolName);
        if (string.Equals(oldNorm, newNorm, StringComparison.Ordinal))
        {
            return 0;
        }

        return RenameMatching(
            p => string.Equals(ImplementPairingKey.NormalizeName(p.ToolProfileName), oldNorm, StringComparison.OrdinalIgnoreCase),
            p => p.ToolProfileName = newNorm);
    }

    public IReadOnlyList<ImplementPairingProfile> ListPairings()
    {
        lock (_gate)
        {
            var list = new List<ImplementPairingProfile>();
            if (!Directory.Exists(PairingsDirectory))
            {
                return list;
            }

            foreach (string path in Directory.EnumerateFiles(PairingsDirectory, "*.json"))
            {
                var read = AtomicJsonFile.Read<ImplementPairingProfile>(
                    path,
                    JsonOptions,
                    validate: static dto => IsStructurallyValid(dto),
                    quarantineOnFailure: false);
                if (read.Loaded && read.Value is not null)
                {
                    list.Add(read.Value);
                }
            }

            return list;
        }
    }

    private int DeleteByPredicate(Func<ImplementPairingProfile, bool> predicate)
    {
        lock (_gate)
        {
            if (!Directory.Exists(PairingsDirectory))
            {
                return 0;
            }

            int count = 0;
            foreach (string path in Directory.GetFiles(PairingsDirectory, "*.json"))
            {
                var read = AtomicJsonFile.Read<ImplementPairingProfile>(
                    path,
                    JsonOptions,
                    validate: static dto => IsStructurallyValid(dto),
                    quarantineOnFailure: false);

                if (read.Loaded && read.Value is not null && predicate(read.Value))
                {
                    if (DeletePrimaryAndBackup(path))
                    {
                        count++;
                    }
                }
            }

            return count;
        }
    }

    private int RenameMatching(
        Func<ImplementPairingProfile, bool> predicate,
        Action<ImplementPairingProfile> updateName)
    {
        lock (_gate)
        {
            if (!Directory.Exists(PairingsDirectory))
            {
                return 0;
            }

            int count = 0;
            var matched = new List<(string OldPath, ImplementPairingProfile Profile)>();

            foreach (string path in Directory.GetFiles(PairingsDirectory, "*.json"))
            {
                var read = AtomicJsonFile.Read<ImplementPairingProfile>(
                    path,
                    JsonOptions,
                    validate: static dto => IsStructurallyValid(dto),
                    quarantineOnFailure: false);

                if (read.Loaded && read.Value is not null && predicate(read.Value))
                {
                    matched.Add((path, read.Value));
                }
            }

            foreach (var (oldPath, profile) in matched)
            {
                updateName(profile);
                string newPath = GetFilePath(profile.VehicleProfileName, profile.ToolProfileName);
                if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                {
                    DeletePrimaryAndBackup(oldPath);
                }

                if (!IsNewerFormat(newPath))
                {
                    profile.LastUpdatedUtc = DateTimeOffset.UtcNow;
                    AtomicJsonFile.WriteJson(newPath, profile, JsonOptions);
                }
                count++;
            }

            return count;
        }
    }

    private string GetFilePath(string vehicleProfileName, string toolProfileName) =>
        Path.Combine(PairingsDirectory, ImplementPairingKey.BuildFileName(vehicleProfileName, toolProfileName));

    private static bool DeletePrimaryAndBackup(string path)
    {
        bool deleted = false;
        if (File.Exists(path))
        {
            File.Delete(path);
            deleted = true;
        }

        string bak = path + AtomicJsonFile.BackupSuffix;
        if (File.Exists(bak))
        {
            File.Delete(bak);
            deleted = true;
        }

        return deleted;
    }

    private static bool IsNewerFormat(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("formatVersion", out var v) && v.ValueKind == JsonValueKind.Number)
            {
                return v.GetInt32() > ImplementPairingProfile.CurrentFormatVersion;
            }
        }
        catch
        {
            // Corrupt primary should not block recovery/overwrite
        }

        return false;
    }

    private static bool IsValidPairing(
        ImplementPairingProfile dto,
        string expectedVehicle,
        string expectedTool)
    {
        if (!IsStructurallyValid(dto))
        {
            return false;
        }

        return string.Equals(
                   ImplementPairingKey.NormalizeName(dto.VehicleProfileName),
                   expectedVehicle,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   ImplementPairingKey.NormalizeName(dto.ToolProfileName),
                   expectedTool,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStructurallyValid(ImplementPairingProfile dto)
    {
        if (dto is null ||
            dto.FormatVersion < 1 ||
            string.IsNullOrWhiteSpace(dto.VehicleProfileName) ||
            string.IsNullOrWhiteSpace(dto.ToolProfileName) ||
            !Enum.IsDefined(typeof(ImplementLinkageType), dto.LinkageType) ||
            dto.TrustedSampleCount < 0 ||
            !double.IsFinite(dto.TotalLearnedDistanceM) ||
            dto.TotalLearnedDistanceM < 0.0)
        {
            return false;
        }

        if (dto.ImplementSlipModel is not null)
        {
            var probe = new OnlineLinearSlipModel(new OnlineSlipModelOptions
            {
                Prior = SlipCoefficients.NominalTrailingTool,
                Bounds = SlipParameterBounds.DefaultImplement
            });
            if (!probe.LoadState(dto.ImplementSlipModel))
            {
                return false;
            }
        }

        if (dto.TractorRearSlipModel is not null)
        {
            var probe = new OnlineLinearSlipModel(new OnlineSlipModelOptions
            {
                Prior = SlipCoefficients.NominalTractorRear,
                Bounds = SlipParameterBounds.DefaultTractorRear
            });
            if (!probe.LoadState(dto.TractorRearSlipModel))
            {
                return false;
            }
        }

        if (dto.SteeringEfficiency is { } eta)
        {
            if (!double.IsFinite(eta.Value) ||
                !double.IsFinite(eta.DataPrecision) ||
                !double.IsFinite(eta.InfoSum) ||
                eta.DataPrecision < 0.0 ||
                eta.SampleCount < 0)
            {
                return false;
            }
        }

        if (dto.ImplementSparseGpModel is not null &&
            !SparseGpSlipModel.ValidateState(dto.ImplementSparseGpModel))
        {
            return false;
        }

        if (dto.TractorRearSparseGpModel is not null &&
            !SparseGpSlipModel.ValidateState(dto.TractorRearSparseGpModel))
        {
            return false;
        }

        return true;
    }
}
