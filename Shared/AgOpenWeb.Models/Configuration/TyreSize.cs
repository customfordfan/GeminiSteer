// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// A tyre's size as written on its side, metric: the width in millimetres, the height of the side as a
/// percentage of the width, and the rim in inches ("540/65R38": 540 mm wide, the side 65 % of that, a 38"
/// rim). Vehicle > Wheels draws the vehicle's tyres to it on the map (<see cref="VehicleConfig.FrontTyre"/>,
/// <see cref="VehicleConfig.RearTyre"/>; fork only). Drawing only.
/// </summary>
public readonly record struct TyreSize(int WidthMm, int AspectPercent, double RimInches)
{
    /// <summary>The tyre's width in metres.</summary>
    public double WidthM => WidthMm / 1000.0;

    /// <summary>The tyre's outside diameter in metres: the rim and the side twice.</summary>
    public double DiameterM => RimInches * 0.0254 + 2 * WidthMm * AspectPercent / 100000.0;

    /// <summary>As the setting keeps it: "540/65R38".</summary>
    public override string ToString() =>
        $"{WidthMm}/{AspectPercent}R{RimInches.ToString("0.#", CultureInfo.InvariantCulture)}";

    // As it is written on a tyre or typed: "540/65R38", "540/65 R38", "IF 650/65 R42 158D", "600/65-28",
    // in capitals or not, or with a space for the slash ("540 65 R38": the on-screen keyboard has the slash
    // among its symbols). A prefix (IF, VF) and what comes after the rim (the load and speed) are left out.
    private static readonly Regex Written = new(
        @"^\s*(?:[A-Za-z]{1,3}\s*)?(\d{3,4})\s*(?:/|\s)\s*(\d{2,3})\s*(?:[A-Za-z]{0,2}\s*)?[Rr-]?\s*(\d{2}(?:[.,]\d)?)(?:\s+\S.*)?\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads a tyre size as it is written on the tyre. Only the metric form (width / aspect R rim) with a width of
    /// 100 to 1500 mm, a side of 20 to 110 % and a rim of 8 to 54 inches: an older size in inches ("18.4R38")
    /// does not give the side's height.
    /// </summary>
    public static bool TryParse(string? text, out TyreSize size)
    {
        size = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Written.Match(text);
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int width)
            || !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int aspect)
            || !double.TryParse(m.Groups[3].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double rim))
            return false;
        if (width is < 100 or > 1500 || aspect is < 20 or > 110 || rim is < 8 or > 54) return false;
        size = new TyreSize(width, aspect, rim);
        return true;
    }

    /// <summary>
    /// The setting's value for what was typed: "" for nothing (the picture's own tyres), the size as
    /// <see cref="ToString"/> writes it, or null when it is not a tyre size.
    /// </summary>
    public static string? Normalise(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return TryParse(text, out var size) ? size.ToString() : null;
    }
}
