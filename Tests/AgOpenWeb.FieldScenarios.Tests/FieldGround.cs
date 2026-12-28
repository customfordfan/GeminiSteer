// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Services.Fields;
using Microsoft.Extensions.DependencyInjection;

namespace AgOpenWeb.FieldScenarios.Tests;

/// <summary>The ground logged in a field's folder (<c>elevation.bin</c>), as both operators look at it.</summary>
internal static class FieldGround
{
    /// <summary>The field just opened is followed now, not at the service's next look a second on: the harness drives
    /// many times faster than a tractor and would have driven most of the pass by then.</summary>
    public static async Task FollowAsync(FieldScenarioRig rig)
    {
        var ground = rig.Services.GetRequiredService<TerrainSurfaceService>();
        await rig.ReadAsync(() => { ground.Tick(); return 0; });
    }

    /// <summary>How many ground points the closed field's folder holds, once the last of them are written (the file is
    /// written on a worker after the close); 0 when there is no file.</summary>
    public static async Task<int> PointsAsync(FieldScenarioRig rig, string field)
    {
        await FollowAsync(rig); // the close seen
        string dir = Path.Combine(rig.FieldsDir, field);
        int last = -1;
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(250);
            int now = GroundFile.Exists(dir) ? GroundFile.Open(dir, 0, _ => { }, (_, _) => { }, readOnly: true).Count : 0;
            if (now == last && i >= 3) break;
            last = now;
        }
        return Math.Max(last, 0);
    }
}
