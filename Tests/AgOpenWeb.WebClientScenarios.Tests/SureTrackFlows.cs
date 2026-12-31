// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels.SureTrack;
using Microsoft.Extensions.DependencyInjection;

namespace AgOpenWeb.WebClientScenarios.Tests;

/// <summary>
/// L: SureTrack lines the operator's way. Nothing is switched on for them: a job is worked with AutoSteer on an
/// ordinary line, and the Tracks window's SureTrack button then offers that job. The lines are measured on the ground:
/// the implement driven along them against where it ran the first time. The careless operator opens the menu with
/// nothing worked, and taps a job and Stop while AutoSteer steers.
/// </summary>
public static class SureTrackFlows
{
    public const string Group = "L: SureTrack lines";
    private const int Slot = 9;
    private const string Field = "Flows SureTrack", Job = "Planting";
    private const double FromN = 60, LengthM = 160;
    private const double MostOffM = 0.05; // the implement on the line, steered, from where it ran

    private static readonly List<(double E, double N)> s_ran = new(); // the implement's way on the pass of L2

    public static async Task RunAsync(Run run)
    {
        await Flow(run, "L1", "No job worked yet", "Careless operator: Tracks › SureTrack lines in a field with nothing worked; AB Lines goes back.", NothingWorkedAsync);
        await Flow(run, "L2", "Lines from a job worked with ordinary AutoSteer", "Careful operator: a job, an A+ line, AutoSteer and Manual sections, two passes at 10 km/h; Tracks › SureTrack lines › the job; AutoSteer on 30 cm beside the first pass.", FromJobAsync);
        await Flow(run, "L3", "A job and Stop tapped while steering", "Careless operator at 10 km/h with AutoSteer on the A+ line: the job tapped; AutoSteer on again; Stop SureTrack Lines.", WhileSteeringAsync);
    }

    private static Task Flow(Run run, string code, string title, string story, Func<FlowOp, Task> body)
        => run.ScenarioAsync(Group, code, title, story, async s =>
        {
            await using var op = await FlowOp.OpenAsync(run, s);
            if (op == null) return;
            if (!await op.Rig.ReadAsync(() => op.Rig.Vm.CurrentFieldName == Field && op.Rig.Vm.CurrentJobTaskName == Job)
                && !await FlowFields.EnsureOpenAsync(op, Slot, Field)) { s.Harness("the SureTrack field could not be opened"); return; }
            await op.ToldAsync(); op.HostSaid();
            await body(op);
            await StopWorkAsync(op);
        }, onTheRunsLine: false);

    // ------------------------------------------------------------------ helpers

    private static string JobInUse(FlowOp op) => op.Rig.Services.GetRequiredService<SureTrackController>().JobInUse;

    private static async Task StopWorkAsync(FlowOp op) => await op.Rig.RunAsync(() =>
    {
        var vm = op.Rig.Vm;
        if (vm.IsAutoSteerEngaged) vm.ToggleAutoSteerCommand?.Execute("scenario end");
        if (vm.IsManualSectionMode) vm.ToggleManualModeCommand?.Execute(null);
        vm.SimulatorSpeedKph = 0;
    });

    private static async Task<bool> OpenMenuAsync(FlowOp op)
    {
        if (!await TrackFlows.OpenTracksAsync(op)) return false;
        await op.Run.ShotAsync(op.S, op.Screen, op.S.Row.Code + "-tracks.png");
        if (!await op.TapAsync("#trk-suretrack", "SureTrack lines")) return false;
        if (await op.WaitOpenAsync("dlg-suretrack", 2000)) return true;
        op.S.Problem(Severity.Bug, "FLOW-MENU-DID-NOT-OPEN", "the SureTrack lines menu did not open");
        return false;
    }

    private static async Task<bool> PickJobAsync(FlowOp op)
    {
        if (!await OpenMenuAsync(op)) return false;
        if (!await op.SeeAsync("document.querySelectorAll('#st-jobs .st-job').length > 0", 4000))
        {
            op.S.Problem(Severity.Bug, "SURETRACK-JOB-NOT-LISTED",
                $"the job worked is not offered (the menu says '{await op.PageAsync<string>("() => document.getElementById('st-msg').textContent")}')");
            return false;
        }
        await op.Run.ShotAsync(op.S, op.Screen, "L-suretrack-menu.png");
        if (!await op.TapRowAsync("#st-jobs .st-job", Job, $"the job '{Job}'")) return false;
        if (await op.HostAsync(() => JobInUse(op) == Job && op.Rig.Vm.SelectedTrack != null, 5000)) return true;
        op.S.Problem(Severity.Bug, "SURETRACK-LINES-NOT-MADE", $"no lines from the job (told {TrackFlows.Said(await op.ToldAsync(), op.HostSaid())})");
        return false;
    }

    /// <summary>The implement's way, a point about every 0.1 s, while the tractor drives <paramref name="metres"/>.</summary>
    private static async Task<List<(double E, double N)>> DriveAsync(FlowOp op, double metres)
    {
        var tool = op.Rig.Services.GetRequiredService<IToolPositionService>();
        var way = new List<(double E, double N)>();
        void Look(GpsCycleResult _) { var p = tool.ToolPosition; lock (way) way.Add((p.Easting, p.Northing)); }
        var cycle = op.Rig.Services.GetRequiredService<IGpsPipelineService>();
        cycle.CycleCompleted += Look;
        try { await op.DriveAsync(metres, 10); }
        finally { cycle.CycleCompleted -= Look; }
        return way;
    }

    private static double Beside(List<(double E, double N)> way, (double E, double N) p)
    {
        double best = double.MaxValue;
        for (int i = 0; i + 1 < way.Count; i++)
            best = Math.Min(best, GeometryMath.PointToSegmentDistance(new Vec2(p.E, p.N),
                new Vec2(way[i].E, way[i].N), new Vec2(way[i + 1].E, way[i + 1].N)));
        return best;
    }

    // ------------------------------------------------------------------ L1-L3

    private static async Task NothingWorkedAsync(FlowOp op)
    {
        if (!await OpenMenuAsync(op)) return;
        string says = await op.PageAsync<string>("() => document.getElementById('st-msg').textContent");
        int rows = (await op.RowsAsync("#st-jobs .st-job")).Count;
        if (rows == 0 && says.Contains("No job in this field has lines yet", StringComparison.Ordinal)) op.S.Ok("the menu says no job has lines yet, and how they come");
        else op.S.Problem(Severity.Bug, "SURETRACK-EMPTY-MENU", $"with nothing worked the menu lists {rows} job(s) and says '{says}'");
        if (!await op.TapAsync("#st-back", "AB Lines")) return;
        if (await op.WaitOpenAsync("dlg-tracks", 2000)) op.S.Ok("AB Lines goes back to the Tracks window");
        else op.S.Problem(Severity.Bug, "FLOW-MENU-DID-NOT-OPEN", "AB Lines did not go back to the Tracks window");
        await op.CloseAllAsync();
    }

    private static async Task FromJobAsync(FlowOp op)
    {
        s_ran.Clear();
        if (!await FieldFlows.StartJobOnAsync(op, Field, Job, "Planting")) return;
        if (await FlowFields.NorthLineAsync(op, Slot, 100) is not { } line) return;
        for (int pass = 0; pass < 2; pass++)
        {
            if (!await FlowFields.SteerOnPassAsync(op, Slot, line, FromN - 20, 0, 10, pass * 8.0)) return;
            await op.DriveAsync(20, 10); // settled on the pass before the sections go on
            if (!await op.Run.TapUntilAsync(op.Screen, "#rn-manual", () => op.Rig.Vm.IsManualSectionMode))
            { op.S.Problem(Severity.Bug, "SECTIONS-DID-NOT-START", "the Manual sections button did not switch the sections on"); return; }
            var way = await DriveAsync(op, LengthM);
            if (pass == 0) s_ran.AddRange(way);
            await op.Run.TapUntilAsync(op.Screen, "#rn-manual", () => !op.Rig.Vm.IsManualSectionMode);
            await StopWorkAsync(op);
        }
        // Another line, 3 m over, chosen as the job is tapped: steered by it, the implement would run elsewhere.
        if (await FlowFields.NorthLineAsync(op, Slot, 103) is null) return;
        if (!await PickJobAsync(op)) return;
        op.S.Ok("the job worked with ordinary AutoSteer is offered, and its lines are made");
        if (!await op.SeeAsync($"scene && scene.sureTrackJob === {JsonSerializer.Serialize(Job)}")) op.S.Problem(Severity.Inconsistency, "SURETRACK-JOB-NOT-SHOWN", "the screen does not show the job whose lines are used");

        if (!await FlowFields.SteerOnPassAsync(op, Slot, line, FromN + 10, 0, 10, 0.3)) return;
        await op.DriveAsync(50, 10);
        var again = await DriveAsync(op, 60);
        var off = again.Select(p => Beside(s_ran, p)).ToArray();
        await op.Run.ShotAsync(op.S, op.Screen, "L2-on-the-line.png");
        double most = off.Length > 0 ? off.Max() : double.NaN;
        op.S.Step(FlowOp.F($"over 60 m on the job's line the implement was at most {most * 100:0.0} cm from where it ran the first time ({off.Length} fixes)"));
        if (most <= MostOffM) op.S.Ok(FlowOp.F($"the implement drives within {MostOffM * 100:0} cm of where it ran in the job"));
        else op.S.Problem(Severity.Bug, "SURETRACK-LINE-OFF", FlowOp.F($"the implement on the job's line ran more than {MostOffM * 100:0} cm from where it ran in the job"));
    }

    private static async Task WhileSteeringAsync(FlowOp op)
    {
        if (s_ran.Count == 0) { op.S.Note("skipped: no job worked (see L2)"); return; }
        await op.Rig.RunAsync(() => op.Rig.Services.GetRequiredService<SureTrackController>().DisableGuidance());
        if (await FlowFields.NorthLineAsync(op, Slot, 100) is not { } line) return;
        if (!await FlowFields.SteerOnPassAsync(op, Slot, line, FromN, 0, 10)) return;
        await op.ToldAsync(); op.HostSaid();

        if (!await PickJobAsync(op)) return;
        await SteeringEndedAsync(op, "the job tapped while steering on the A+ line");

        await StopWorkAsync(op);
        if (!await FlowFields.SteerOnPassAsync(op, Slot, line, FromN + 20, 0, 10)) return;
        await op.ToldAsync(); op.HostSaid();
        if (!await OpenMenuAsync(op)) return;
        if (!await op.TapAsync("#st-stop", "Stop SureTrack Lines")) return;
        if (!await op.HostAsync(() => JobInUse(op).Length == 0)) { op.S.Problem(Severity.Bug, "SURETRACK-NOT-STOPPED", "Stop SureTrack Lines left the lines in use"); return; }
        await SteeringEndedAsync(op, "Stop SureTrack Lines while steering on them");
        await op.CloseAllAsync();
    }

    /// <summary>The line under the tractor went: AutoSteer is off, at the module too, and never on the new line by itself.</summary>
    private static async Task SteeringEndedAsync(FlowOp op, string what)
    {
        long t0 = ModuleListener.NowMs;
        bool off = await op.HostAsync(() => !op.Rig.Vm.IsAutoSteerEngaged, 2000);
        bool module = await op.Run.WaitModuleAsync(m => !m.Steering, t0, 2000) != null;
        string told = TrackFlows.Said(await op.ToldAsync(), op.HostSaid());
        if (off && module) op.S.Ok($"{what}: AutoSteer went off (told {told})");
        else op.S.Problem(Severity.Bug, "SURETRACK-STILL-STEERING", $"{what}: AutoSteer {(off ? "off on the host but not at the module" : "stayed on")}");
    }
}
