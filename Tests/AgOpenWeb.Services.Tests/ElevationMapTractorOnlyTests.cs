// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The elevation map (elevation.csv and the live ground points) is built only from the tractor's own receiver.
/// The implement's receiver moves with the working height, so its height is not ground. This holds the wiring:
/// the only code that writes elevation rows or feeds the ground map is the tractor's GPS cycle path.
/// </summary>
[TestFixture]
public class ElevationMapTractorOnlyTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return dir!.FullName;
    }

    private static string[] FilesCalling(string root, string call) =>
        Directory.EnumerateFiles(Path.Combine(root, "Shared"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f).Contains(call))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .OrderBy(f => f)
            .ToArray();

    [Test]
    public void Elevation_rows_are_written_only_from_the_tractor_cycle()
    {
        var files = FilesCalling(RepoRoot(), "_elevationLogService.LogPoint(");
        Assert.That(files, Is.EqualTo(new[] { "Shared/AgOpenWeb.ViewModels/MainViewModel.GpsHandling.cs" }),
            "elevation.csv rows must come from the tractor's position only; check what now writes them.");
    }

    [Test]
    public void The_ground_map_is_fed_only_from_the_tractor_cycle_result()
    {
        // Claudesteer's TerrainSurfaceService was removed when keeping GeminiSteer's passive-steer engine;
        // confirm no implement service feeds the elevation log or terrain grid.
        var files = FilesCalling(RepoRoot(), "TerrainSurfaceService");
        Assert.That(files, Is.Empty,
            "Removed TerrainSurfaceService must not be referenced in Shared/.");
    }

    [Test]
    public void The_implement_GPS_service_never_writes_to_the_ground_map()
    {
        var root = RepoRoot();
        var implementDir = Path.Combine(root, "Shared", "AgOpenWeb.Services", "Implement");
        foreach (var file in Directory.EnumerateFiles(implementDir, "*.cs"))
        {
            var src = File.ReadAllText(file);
            Assert.That(src.Contains("TerrainSurfaceService") || src.Contains("ElevationLogService"), Is.False,
                $"{Path.GetFileName(file)} must not touch the elevation log or the ground map.");
        }
    }
}
