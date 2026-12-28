// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Models.Tool;

/// <summary>
/// The crop rows of the implement in use, from its sections: <see cref="ToolConfig.RowsPerSection"/> rows in each,
/// evenly across the section's own width (one row: in its middle). Pure; nothing else says how many rows there are.
/// </summary>
public static class ImplementRows
{
    /// <summary>How many rows the implement has.</summary>
    public static int Count(ConfigurationStore store) =>
        Math.Clamp(store.NumSections, 1, ToolConfig.MaxSections) * Math.Max(1, store.Tool.RowsPerSection);

    /// <summary>The mean distance between two rows side by side, metres; one row alone: the implement's width.</summary>
    public static double Spacing(ConfigurationStore store)
    {
        int rows = Count(store);
        double width = store.ActualToolWidth;
        if (rows < 2) return width;
        int sections = Math.Clamp(store.NumSections, 1, ToolConfig.MaxSections);
        int perSection = Math.Max(1, store.Tool.RowsPerSection);
        // From the first row's middle to the last one's: the width less half a row at each end.
        double ends = (store.Tool.GetSectionWidth(0) + store.Tool.GetSectionWidth(sections - 1)) / 100.0 / (2 * perSection);
        return (width - ends) / (rows - 1);
    }

    /// <summary>Where a row lies across the implement, metres, between its section's two edges.</summary>
    /// <param name="rowInSection">The row's place in the section, 0 the one nearest <paramref name="left"/>.</param>
    public static double Across(double left, double right, int rowInSection, int rowsPerSection) =>
        left + (rowInSection + 0.5) * (right - left) / rowsPerSection;

    /// <summary>How many rows <paramref name="rowSpacing"/> metres apart an implement this wide covers, at least one.</summary>
    public static int Covered(double width, double rowSpacing) =>
        width > 0 && rowSpacing > 0 && double.IsFinite(width / rowSpacing)
            ? Math.Max(1, (int)Math.Round(width / rowSpacing, MidpointRounding.AwayFromZero))
            : 1;
}
