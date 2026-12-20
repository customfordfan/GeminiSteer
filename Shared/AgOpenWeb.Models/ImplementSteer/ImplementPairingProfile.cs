// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Security.Cryptography;
using System.Text;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Serializable scalar Bayesian state (e.g., baseline tractor steering efficiency eta).
/// </summary>
public sealed class LearnedScalarState
{
    public double Value { get; set; } = 1.0;
    public double DataPrecision { get; set; }
    public double InfoSum { get; set; }
    public int SampleCount { get; set; }
}

/// <summary>
/// Persisted online-learned steering and sideslip profile bound to one unique
/// (Tractor Vehicle Profile + Implement Tool Profile) combination.
/// Swapping tractors or implements loads the matching pairing profile cleanly
/// without contaminating other rigs.
/// </summary>
public sealed class ImplementPairingProfile
{
    public const int CurrentFormatVersion = 2;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string VehicleProfileName { get; set; } = "Default";
    public string ToolProfileName { get; set; } = "Default";
    public ImplementLinkageType LinkageType { get; set; } = ImplementLinkageType.RearMounted;
    public DateTimeOffset LastUpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public int TrustedSampleCount { get; set; }
    public double TotalLearnedDistanceM { get; set; }

    public LearnedLinearModelState? ImplementSlipModel { get; set; }
    public LearnedLinearModelState? TractorRearSlipModel { get; set; }
    public LearnedScalarState? SteeringEfficiency { get; set; }
    public LearnedSparseGpState? ImplementSparseGpModel { get; set; }
    public LearnedSparseGpState? TractorRearSparseGpModel { get; set; }

    public static ImplementPairingProfile CreateDefault(
        string vehicleProfileName,
        string toolProfileName,
        ImplementLinkageType linkageType)
    {
        return new ImplementPairingProfile
        {
            FormatVersion = CurrentFormatVersion,
            VehicleProfileName = ImplementPairingKey.NormalizeName(vehicleProfileName),
            ToolProfileName = ImplementPairingKey.NormalizeName(toolProfileName),
            LinkageType = linkageType,
            LastUpdatedUtc = DateTimeOffset.UtcNow,
            TrustedSampleCount = 0,
            TotalLearnedDistanceM = 0.0
        };
    }
}

/// <summary>
/// Deterministic cross-platform file-naming helper for (Vehicle + Tool) pairing profiles.
/// </summary>
public static class ImplementPairingKey
{
    public static string NormalizeName(string? name)
    {
        return string.IsNullOrWhiteSpace(name) ? "Default" : name.Trim();
    }

    public static string BuildCanonicalPairId(string vehicleProfileName, string toolProfileName)
    {
        string v = NormalizeName(vehicleProfileName).ToUpperInvariant();
        string t = NormalizeName(toolProfileName).ToUpperInvariant();
        return string.Concat(v, "\0", t);
    }

    public static string BuildFileName(string vehicleProfileName, string toolProfileName)
    {
        string vNorm = NormalizeName(vehicleProfileName);
        string tNorm = NormalizeName(toolProfileName);
        string vSlug = ToSafeSlug(vNorm, 28);
        string tSlug = ToSafeSlug(tNorm, 28);

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(BuildCanonicalPairId(vNorm, tNorm)));
        Span<char> hex = stackalloc char[8];
        const string hexChars = "0123456789abcdef";
        for (int i = 0; i < 4; i++)
        {
            hex[i * 2] = hexChars[(hashBytes[i] >> 4) & 0xF];
            hex[i * 2 + 1] = hexChars[hashBytes[i] & 0xF];
        }

        return $"{vSlug}__{tSlug}__{new string(hex)}.json";
    }

    private static string ToSafeSlug(string value, int maxLen)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxLen));
        foreach (char c in value)
        {
            if (sb.Length >= maxLen) break;
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')
            {
                sb.Append(c);
            }
            else if (c >= 'A' && c <= 'Z')
            {
                sb.Append((char)(c + ('a' - 'A')));
            }
            else
            {
                sb.Append('_');
            }
        }
        return sb.Length > 0 ? sb.ToString() : "default";
    }
}

/// <summary>
/// Maps AgOpenWeb <see cref="ToolConfig"/> attachment flags to <see cref="ImplementLinkageType"/>.
/// </summary>
public static class ImplementLinkageTypeResolver
{
    public static ImplementLinkageType FromToolConfig(ToolConfig? tool)
    {
        if (tool is null)
        {
            return ImplementLinkageType.RearMounted;
        }

        if (tool.IsToolFrontFixed) return ImplementLinkageType.FrontMounted;
        if (tool.IsToolRearFixed) return ImplementLinkageType.RearMounted;
        if (tool.IsToolTBT) return ImplementLinkageType.TowBetweenTractor;
        if (tool.IsToolTrailing) return ImplementLinkageType.Trailing;
        return ImplementLinkageType.RearMounted;
    }
}
