// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Services.Profile;

/// <summary>
/// The pass width of every tool profile in the data folder (its sections' width less its overlap), so a field's lines
/// saved with no width kept can be read in the width they were counted in (<c>TrackPassPosition.CountedWidth</c>, used
/// by <c>TrackFile.Load</c>). Each profile is read into a store of its own, as the profile previews are, and a profile
/// that does not read is left out. No state, so any thread; it reads the folder each time it is asked (a field
/// opening). Fork only.
/// </summary>
public static class ToolProfilePassWidths
{
    public static IReadOnlyList<double> Read(string? toolsDirectory)
    {
        var widths = new List<double>();
        if (string.IsNullOrEmpty(toolsDirectory) || !Directory.Exists(toolsDirectory)) return widths;
        string[] files;
        try { files = Directory.GetFiles(toolsDirectory, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return widths; }
        foreach (var file in files)
        {
            var store = new ConfigurationStore();
            try
            {
                if (!ToolProfileJsonService.Load(toolsDirectory, Path.GetFileNameWithoutExtension(file), store, out _, out _,
                        quarantineOnFailure: false))
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                continue;
            }
            double width = store.ActualToolWidth - store.Tool.Overlap;
            if (width > 0 && double.IsFinite(width)) widths.Add(width);
        }
        return widths;
    }
}
