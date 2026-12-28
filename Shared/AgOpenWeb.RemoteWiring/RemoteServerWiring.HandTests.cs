// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using AgOpenWeb.Services.HandTests;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace AgOpenWeb.RemoteWiring;

// Fork only: the guided hand tests' web commands (Docs/HAND_TESTS.md). Each goes to HandTestService; the view
// model is not involved. They need control like every command (an observer sees the test and changes nothing).
public static partial class RemoteServerWiring
{
    /// <summary>The hand test service's state for the page (its snapshot, made on the host loop), what the app tells the
    /// operator noted with the test being done (the operator log's lines, AutoSteer on and off), and the runner that
    /// prepares a test (pack version 2) by the paths a screen uses.</summary>
    internal static HandTestSetupRunner? WireHandTests(AgOpenWeb.RemoteServer.RemoteServerHost server, HandTestService? tests,
        IServiceProvider services, AgOpenWeb.ViewModels.MainViewModel vm, AgOpenWeb.Services.Logging.OperatorMessageLog operatorLog)
    {
        if (tests is null) return null;
        server.HandTestsProvider = () => { var s = tests.Snapshot; return (s.Version, s.Json); };
        // A result the disk refused is said at once (the window says it too until it is written).
        tests.WriteFailed += server.ShowToast;

        // Told from any thread (a toast from the GPS cycle's results, a sound): noted on the host loop, which owns the test,
        // with the moment it was told, so a line posted just before a test's steps are shown is not put with it (Sourcery
        // on fork #406).
        var ui = services.GetRequiredService<IUiDispatcher>();
        operatorLog.Told += line =>
        {
            var at = DateTimeOffset.UtcNow;
            ui.Post(() => tests.Seen(line, at));
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(vm.IsAutoSteerEngaged)) return;
            var at = DateTimeOffset.UtcNow;
            string what = vm.IsAutoSteerEngaged
                ? "AutoSteer on"
                : string.Create(CultureInfo.InvariantCulture, $"AutoSteer off at {vm.SpeedKmh:0.0} km/h");
            ui.Post(() => tests.Seen(what, at));
        };

        var settings = services.GetRequiredService<ISettingsService>();
        return new HandTestSetupRunner(tests, vm,
            services.GetRequiredService<AgOpenWeb.Models.Configuration.ConfigurationStore>(),
            services.GetRequiredService<IConfigurationService>(),
            services.GetRequiredService<AgOpenWeb.Services.IFieldService>(),
            () => HandTestSetupRunner.FieldsRoot(settings),
            name => ApplyFieldCommand(vm, "field.openOnly", name),
            server.ShowToast,
            services.GetRequiredService<IUiTimerFactory>(),
            services.GetRequiredService<IGpsSimulationService>(),
            services.GetRequiredService<IAutoSteerService>(),
            services.GetRequiredService<IJobService>(),
            // field \t work type \t notes \t job name, as Field Operations' Start New Job sends it.
            (name, job, notes) => ApplyFieldCommand(vm, "field.startJob", string.Join('\t', name, "", notes, job)));
    }

    /// <summary>
    /// A <c>handtest.*</c> command, on the host loop:
    /// <c>handtest.load|json</c> (a pack file picked on the page), <c>handtest.start|id</c>, <c>handtest.step|n</c>
    /// (show step n, from 0), <c>handtest.mark|n|ok|not|none</c>, <c>handtest.note|text</c>,
    /// <c>handtest.finish|passed|failed</c> and <c>handtest.stop</c>; for a test with a setup, <c>handtest.prepare</c>
    /// (the app prepares it) and <c>handtest.byHand</c> (the operator does); <c>handtest.putBack</c> and
    /// <c>handtest.leave</c> for the profiles a test the app stopped during had loaded over; for the shared folder (a
    /// cloud drive's folder the pack is read from and the results written to), <c>handtest.sync</c> (look at it now),
    /// <c>handtest.findFolder</c> (look for it in this computer's cloud drives) and <c>handtest.folder|path</c> (use
    /// that folder, "" for none). A refusal is a toast.
    /// </summary>
    internal static void HandTestCommand(HandTestService tests, HandTestSetupRunner? setup,
        AgOpenWeb.RemoteServer.RemoteServerHost server, string cmd, string arg)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (cmd)
        {
            case "handtest.load":
            {
                var refusal = tests.Load(arg);
                server.ShowToast(refusal is null
                    ? string.Create(inv, $"Hand tests loaded: {tests.Pack!.Tests.Count} tests")
                    : "Hand tests not loaded: " + refusal);
                return;
            }
            case "handtest.start":
                if (!int.TryParse(arg, NumberStyles.Integer, inv, out var id)) return;
                if (tests.Begin(id) is { } notStarted) server.ShowToast(notStarted);
                return;
            case "handtest.step":
                if (int.TryParse(arg, NumberStyles.Integer, inv, out var step)) tests.GoTo(step);
                return;
            case "handtest.mark":
            {
                var p = arg.Split('|');
                if (p.Length != 2 || !int.TryParse(p[0], NumberStyles.Integer, inv, out var n)) return;
                var mark = p[1] switch { "ok" => HandTestMark.AsExpected, "not" => HandTestMark.NotAsExpected, _ => HandTestMark.None };
                tests.Mark(n, mark);
                return;
            }
            case "handtest.note":
                tests.SetNote(arg);
                return;
            case "handtest.finish":
                if (arg is "passed" or "failed") tests.Finish(arg == "passed");
                return;
            case "handtest.stop":
                tests.Stop();
                return;
            case "handtest.prepare":
                setup?.Prepare();
                return;
            case "handtest.byHand":
                setup?.Cancel();
                tests.SetupByHand();
                return;
            case "handtest.putBack":
                setup?.PutBackStranded();
                return;
            case "handtest.leave":
                tests.ForgetStranded();
                return;
            case "handtest.sync":
                tests.Sync();
                return;
            case "handtest.findFolder":
                tests.FindSyncFolder();
                return;
            case "handtest.folder":
                if (tests.SetSyncFolder(arg) is { } notUsed) server.ShowToast("Shared folder not used: " + notUsed);
                return;
        }
    }
}
