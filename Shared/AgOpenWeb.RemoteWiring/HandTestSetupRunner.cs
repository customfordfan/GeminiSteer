// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.HandTests;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.HandTests;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels;

namespace AgOpenWeb.RemoteWiring;

/// <summary>
/// Prepares a hand test (fork only, pack version 2, <see cref="HandTestSetup"/>) when the operator says Prepare, by
/// the paths a screen uses: it checks what the test needs (the simulator, the real receiver, RTK; switched by the
/// operator, never by the app), loads the vehicle and tool profiles (<c>ProfilePicker</c>, as the profile picker),
/// makes the test's copy of the field (<see cref="HandTestFieldCopy"/>), opens the field (<c>field.openOnly</c>, as
/// Field Operations, or <c>field.startJob</c> for a test that starts a new job in its copy, so nothing is painted), sets
/// the U-turn skip in the copy (the skip mode and rows buttons' commands, each tap saved to the copy as a tap is), chooses
/// the track (<see cref="MainViewModel.SelectTrackAt"/>, as the tracks list) and puts the
/// simulator at the test's start, standing (<see cref="MainViewModel.SetSimulatorCoordinates"/>, as the simulator's
/// GPS dialog, then its heading, as the field move puts it back). Each is
/// told on the screen as it is done; the first that cannot be done stops it, and says why. When the test ends, the
/// profiles it loaded are put back, and the U-turn skip too where it is not kept per field (the Fork Extra off: it would
/// carry to the next field).
/// <para>
/// It never turns on AutoSteer, the sections, Bench or Free Drive, never switches the simulator, writes no field but
/// the test's own copy and deletes nothing. It changes nothing while AutoSteer is on or the app drives the steering
/// otherwise (Free Drive, the steer wizard, Bench), nor with a real receiver while the tractor moves: asked before each change (<see cref="HandTestSetupRules.HoldFor"/>), as the field takes a while to open
/// and the test ends whenever the operator says. The track, the skip and the start are set only once the field has
/// finished opening (its last step announced and the busy overlay gone): the field's own open steps load its skip, its
/// tracks and move the simulator, and would undo them. A new job counts only when it is the one asked for, by its name.
/// </para>
/// <para>Thread: the host loop only (the web commands run there; its wait for the field is a host-loop timer).</para>
/// </summary>
internal sealed class HandTestSetupRunner
{
    /// <summary>How long a field may take to open before the setup stops.</summary>
    public static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The fastest a real tractor may go while the setup changes its field, line or profiles, km/h.</summary>
    public const double MaxSpeedKmh = HandTestSetupRules.MaxSpeedKmh;

    private readonly HandTestService _tests;
    private readonly MainViewModel _vm;
    private readonly ApplicationState _state;
    private readonly ConfigurationStore _store;
    private readonly IConfigurationService _config;
    private readonly IFieldService _fields;
    private readonly Func<string> _fieldsRoot;
    private readonly Action<string> _openField;
    private readonly Action<string> _toast;
    private readonly IUiTimer _wait;
    private readonly IGpsSimulationService _sim;
    private readonly IAutoSteerService _autoSteer;
    private readonly IJobService _jobs;
    private readonly Action<string, string, string> _startJob;

    private HandTestSetup? _setup;
    private int _testId;
    private string _done = "";
    private string _restoreVehicle = "", _restoreTool = "";
    private DateTimeOffset _openBy;
    private bool _waitForJob;
    private Guid? _jobBefore;
    private string _jobName = "";
    // This Prepare asked for the field to open, and the field's open has since been announced (its last step).
    private bool _askedOpen, _announced;
    // This Prepare opened a field, started a job or waited for an open under way: time has passed since the hold was
    // asked, and it is asked again before the setup is done.
    private bool _waited;
    // The skip before the test set it (its id, mode and rows) and whether the skip was kept per field then: put back when
    // the test ends only if it was not (each field keeps its own; the Fork Extra switched meanwhile changes nothing).
    private (int Test, int Mode, int Rows, bool PerField)? _restoreSkip;
    // Auto Track on at Prepare: a field opened or a track chosen turns it off, as from a screen (AgOpenGPS: off with the
    // job, and off when a track is picked, so the line is not swapped for the nearest one). Said, so it is not a surprise.
    private bool _autoTrackWas;

    public HandTestSetupRunner(HandTestService tests, MainViewModel vm, ConfigurationStore store, IConfigurationService config,
        IFieldService fields, Func<string> fieldsRoot, Action<string> openField, Action<string> toast, IUiTimerFactory timers,
        IGpsSimulationService sim, IAutoSteerService autoSteer, IJobService jobs, Action<string, string, string> startJob)
    {
        _sim = sim;
        _autoSteer = autoSteer;
        _jobs = jobs;
        _startJob = startJob;
        _tests = tests;
        _vm = vm;
        _state = vm.State;
        _store = store;
        _config = config;
        _fields = fields;
        _fieldsRoot = fieldsRoot;
        _openField = openField;
        _toast = toast;
        _wait = timers.Create();
        _wait.Interval = TimeSpan.FromMilliseconds(250);
        _wait.Tick += (_, _) => WaitForField();
        tests.Ended += PutBack;
        vm.FieldFullyLoaded += OnFieldLoaded;
    }

    /// <summary>The operator said Prepare: the test being done is prepared, or the screen says why not.</summary>
    public void Prepare()
    {
        if (_tests.Running is not { Setup: HandTestSetupStage.Planned or HandTestSetupStage.Failed } run
            || _tests.Pack?.Find(run.Id)?.Setup is not { } asked)
            return;
        _wait.Stop();
        var setup = _setup = OnDisk(asked);
        _testId = run.Id;
        _done = "";
        _restoreVehicle = _restoreTool = "";
        _waitForJob = false;
        _askedOpen = _announced = _waited = false;
        _jobName = "";
        _autoTrackWas = _vm.IsAutoTrackEnabled;
        _tests.SetupBegun();

        // The pack reader refuses these without a copy; a setup made another way is refused here too, before anything.
        if (setup.NeedsACopyFor is { } what) { Fail($"This test sets {what}, which is done only in a copy of the field, and it has none"); return; }
        if (WhyNotNow(setup) is { } notNow) { Fail(notNow); return; }

        // The profiles, the outgoing pair saved first (as the profile picker does).
        string vehicle = setup.Vehicle.Length > 0 ? setup.Vehicle : _store.ActiveVehicleProfileName;
        string tool = setup.Tool.Length > 0 ? setup.Tool : _store.ActiveToolProfileName;
        if (vehicle != _store.ActiveVehicleProfileName || tool != _store.ActiveToolProfileName)
        {
            _tests.SetupDoing($"Loading the profiles {vehicle} and {tool}");
            // Kept before the load: one that loads the vehicle and then refuses (a tool that does not fit it) has changed
            // the profiles all the same, and they are put back when the test ends (PutBack does nothing where they are).
            _restoreVehicle = _store.ActiveVehicleProfileName;
            _restoreTool = _store.ActiveToolProfileName;
            var why = AgOpenWeb.Services.Profile.ProfilePicker.Apply(_store, _config, "profile.load", vehicle + "\t" + tool);
            // With the run at once: the operator may take the setup over, or stop the test, while the field opens.
            if (_store.ActiveVehicleProfileName != _restoreVehicle || _store.ActiveToolProfileName != _restoreTool)
                _tests.SetupLoadedProfiles(_restoreVehicle, _restoreTool);
            if (why is not null)
            {
                Fail(why);
                return;
            }
            Did($"profiles {vehicle} and {tool} loaded");
        }

        // The test's copy of the field, made once.
        if (setup.Copy.Length > 0)
        {
            _tests.SetupDoing($"Making the field {setup.Copy} from {setup.Field}");
            var (made, refusal) = HandTestFieldCopy.Ensure(_fields, _fieldsRoot(), setup, run.Id, DateTimeOffset.UtcNow);
            if (refusal is not null) { Fail(refusal); return; }
            if (made == HandTestFieldCopy.Outcome.Made) Did($"field {setup.Copy} made from {setup.Field}");
        }

        string field = setup.FieldToOpen;
        if (setup.NewJob)
        {
            // Always: a copy open from a test before has its painting, and a job resumed by hand has its own.
            _tests.SetupDoing($"Starting a new job in the field {field}");
            _jobBefore = _jobs.ActiveJob?.Id;
            _jobName = HandTestSetupRules.NewJobName(run.Id, DateTime.Now);
            _waitForJob = true;
            _askedOpen = _waited = true;
            _openBy = DateTimeOffset.UtcNow + OpenTimeout;
            _startJob(field, _jobName,
                string.Create(CultureInfo.InvariantCulture, $"Started by hand test {run.Id} so that nothing is painted"));
            if (FieldReady()) { Opened(); return; }
            _wait.Start();
            return;
        }
        if (field.Length > 0 && OpenFieldName() != field)
        {
            _tests.SetupDoing($"Opening the field {field}");
            _askedOpen = _waited = true;
            _openBy = DateTimeOffset.UtcNow + OpenTimeout;
            _openField(field);
            if (FieldReady()) { Opened(); return; }
            _wait.Start();
            return;
        }
        if (field.Length > 0 && _state.UI.IsBusy)
        {
            // Open already, but an open or close by a screen is still under way: its steps would undo the track, skip, start.
            _tests.SetupDoing($"Waiting for the field {field} to finish opening");
            _waited = true;
            _openBy = DateTimeOffset.UtcNow + OpenTimeout;
            _wait.Start();
            return;
        }
        Opened();
    }

    // The pack's field and copy by the names their folders have: a field written in other capitals than on the disk is
    // found as Field Operations finds it (the exact name first), so the setup does not say it is missing or wait for an
    // open field of another spelling (Sourcery on fork #406).
    private HandTestSetup OnDisk(HandTestSetup setup)
    {
        string root = _fieldsRoot();
        string field = setup.Field.Length > 0 ? FieldNames.ExistingTwin(root, setup.Field) ?? setup.Field : "";
        string copy = setup.Copy.Length > 0 ? FieldNames.ExistingTwin(root, setup.Copy) ?? setup.Copy : "";
        return field == setup.Field && copy == setup.Copy ? setup : setup with { Field = field, Copy = copy };
    }

    /// <summary>The operator leaves the setup to himself, or the test ends: a wait for the field is dropped.</summary>
    public void Cancel()
    {
        _wait.Stop();
        _setup = null;
    }

    private void WaitForField()
    {
        if (_setup is null || _tests.Running is not { Setup: HandTestSetupStage.Preparing } run || run.Id != _testId)
        {
            _wait.Stop();
            return;
        }
        if (FieldReady()) { _wait.Stop(); Opened(); return; }
        if (DateTimeOffset.UtcNow < _openBy) return;
        _wait.Stop();
        Fail(_waitForJob
            ? $"The new job in the field {_setup.FieldToOpen} did not start. If the screen asks something (a job to save), answer it, then Try Again"
            : $"The field {_setup.FieldToOpen} did not open. If the screen asks something (a job to save), answer it, then Prepare again");
    }

    // The field's open announced: its last step, after every step that loads its skip and tracks and moves the simulator.
    private void OnFieldLoaded(Field? field)
    {
        if (_setup is not null && _askedOpen && field is not null && field.Name == _setup.FieldToOpen) _announced = true;
    }

    // The field to open is open and done opening (asked for here: announced since; and no open or close under way, the
    // busy overlay), and with the new job asked for: the one this Prepare started, by its name, not any other.
    private bool FieldReady()
    {
        if (_state.UI.IsBusy) return false;
        if (OpenFieldName() != _setup!.FieldToOpen) return false;
        if (_askedOpen && !_announced) return false;
        return !_waitForJob || HandTestSetupRules.IsTheJobAsked(_jobs.ActiveJob, _setup.FieldToOpen, _jobName, _jobBefore);
    }

    // The field is open (or none was asked for): the track, then done.
    private void Opened()
    {
        var setup = _setup!;
        if (setup.FieldToOpen.Length > 0 && OpenFieldName() == setup.FieldToOpen)
            Did(_waitForJob ? $"field {setup.FieldToOpen} open with the new job {_jobs.ActiveJob?.TaskName}" : $"field {setup.FieldToOpen} open");
        // Asked again after a field opened, a job started or a wait for either (it took a while, and AutoSteer may be on
        // now, the steering driven or the tractor moving), and before a skip, track or start is set: a setup that was
        // only a field or a new job is not said to be prepared then either (Sourcery on fork #488).
        if ((_waited || setup.Skip is not null || setup.Track.Length > 0 || setup.Start is not null) && HoldText(Hold()) is { } hold)
        {
            Fail(hold);
            return;
        }
        if (setup.Skip is { } skip && !SetSkip(skip)) return;
        if (setup.Track.Length > 0)
        {
            var named = new List<int>();
            for (int i = 0; i < _vm.SavedTracks.Count; i++)
                if (_vm.SavedTracks[i].Name == setup.Track) named.Add(i);
            if (named.Count == 0) { Fail($"The field {OpenFieldName()} has no track named {setup.Track}"); return; }
            // Two of that name: which one the test means can't be told (Sourcery on fork #406).
            if (named.Count > 1)
            {
                Fail($"The field {OpenFieldName()} has {named.Count} tracks named {setup.Track}: give each a name of its own, then Try Again");
                return;
            }
            var track = _vm.SavedTracks[named[0]];
            if (!ReferenceEquals(_vm.SelectedTrack, track))
            {
                _vm.SelectTrackAt(named[0]);
                if (!ReferenceEquals(_vm.SelectedTrack, track)) { Fail($"The track {setup.Track} could not be chosen (is it hidden?)"); return; }
            }
            Did($"track {setup.Track} chosen");
        }
        if (setup.Start is { } start)
        {
            if (!_vm.IsSimulatorEnabled) { Fail("This test is done with the simulator: turn it on (app menu › Simulator), then Prepare again"); return; }
            // The field's own plane, as the field's points are kept (field.geojson) and the map's box is worked out.
            var plane = new LocalPlane(new Wgs84(_state.Field.OriginLatitude, _state.Field.OriginLongitude), new SharedFieldProperties());
            var at = plane.ConvertGeoCoordToWgs84(new GeoCoord(start.N, start.E));
            _vm.SetSimulatorCoordinates(at.Latitude, at.Longitude); // standing, the wheels straight
            _sim.SetHeading(start.Heading * Math.PI / 180.0);
            Did(string.Create(CultureInfo.InvariantCulture, $"simulator at the start, facing {start.Heading:0}°"));
        }
        if (_autoTrackWas && !_vm.IsAutoTrackEnabled)
            Did("Auto Track off, as a field opened or a track chosen turns it off");
        _setup = null;
        _tests.SetupDone(_done.Length > 0 ? Capital(_done) : "Everything was already as the test needs it", _restoreVehicle, _restoreTool);
    }

    // The U-turn skip, by the skip buttons' commands (each tap saves it to the open field, the test's copy, as a tap does):
    // the mode button until the mode is the test's, then the rows button until the rows are.
    private bool SetSkip(HandTestSkip skip)
    {
        if (OpenFieldName() != _setup!.Copy || _setup.Copy.Length == 0)
        {
            Fail("The U-turn skip is set only in the test's copy of the field, and it is not open");
            return false;
        }
        int mode = (int)skip.Mode;
        if (_vm.UTurnSkipMode != mode || _vm.UTurnSkipRows != skip.Rows)
        {
            if (_restoreSkip is not { } kept || kept.Test != _testId)
                _restoreSkip = (_testId, _vm.UTurnSkipMode, _vm.UTurnSkipRows, _store.ForkExtras.IsOn(ForkExtra.UTurnSkipPerField));
            for (int i = 0; i < 3 && _vm.UTurnSkipMode != mode; i++) _vm.ToggleUTurnSkipRowsCommand?.Execute(null);
            for (int i = 0; i <= HandTestSkip.MaxRows && _vm.UTurnSkipRows != skip.Rows; i++) _vm.CycleUTurnSkipRowsCommand?.Execute(null);
            if (_vm.UTurnSkipMode != mode || _vm.UTurnSkipRows != skip.Rows)
            {
                Fail($"The U-turn skip could not be set to {skip.Text}: set it with the skip buttons, then Try Again");
                return false;
            }
        }
        Did("U-turn skip " + skip.Text);
        return true;
    }

    // What stops the setup before it changes anything: AutoSteer on, a real tractor moving, what the test needs.
    private string? WhyNotNow(HandTestSetup setup)
    {
        bool changes = !setup.OpensNothing || setup.Copy.Length > 0;
        if (changes && HoldText(Hold()) is { } hold) return hold;
        foreach (var need in setup.Needs)
        {
            switch (need)
            {
                case HandTestNeed.Simulator when !_vm.IsSimulatorEnabled:
                    return "This test is done with the simulator: turn it on (app menu › Simulator), then Prepare again";
                case HandTestNeed.RealGps or HandTestNeed.Rtk when _vm.IsSimulatorEnabled:
                    return "This test needs the real receiver: turn the simulator off, then Prepare again";
                case HandTestNeed.RealGps or HandTestNeed.Rtk when !_state.Connections.IsGpsDataOk:
                    return "No position from the receiver: check the GPS, then Prepare again";
                case HandTestNeed.Rtk when _state.Vehicle.FixQuality != 4:
                    return $"This test needs RTK fixed, the receiver has {_state.Vehicle.FixQualityText}: wait for RTK, then Prepare again";
            }
        }
        return null;
    }

    // AutoSteer on, the steering driven otherwise, or a real tractor moving: nothing is changed now.
    private HandTestHold Hold() => HandTestSetupRules.HoldFor(_vm.IsAutoSteerEngaged, SteeringDriven(), _vm.IsSimulatorEnabled, _vm.SpeedKmh);

    // The app drives the steer module with AutoSteer off: Free Drive (the AutoSteer page's or the module's), the steer
    // wizard (its tests move the wheels), Bench (the simulator steering the real module). Read, never switched.
    private bool SteeringDriven() =>
        _autoSteer.IsInFreeDriveMode || _vm.AutoSteerConfigViewModel?.IsFreeDriveMode == true
        || _vm.IsSteerWizardOpen || _vm.IsSimulatorDrivingSteering;

    private static string? HoldText(HandTestHold hold) => hold switch
    {
        HandTestHold.AutoSteerOn => "Turn AutoSteer off first: the test's field, line, skip and profiles are not changed while it steers",
        HandTestHold.SteeringDriven => "Turn Free Drive, Bench and the steer wizard off first: the test's field, line, skip and profiles are not changed while the app drives the steering",
        HandTestHold.Moving => "Stop the tractor first: the test's field, line, skip and profiles are changed only standing still",
        _ => null,
    };

    private void Did(string what) => _done = _done.Length == 0 ? what : _done + "; " + what;

    private void Fail(string why)
    {
        _wait.Stop();
        _waitForJob = false;
        _askedOpen = false;
        _setup = null;
        _tests.SetupFailed(_done.Length > 0 ? why + " (done before it: " + _done + ")" : why, _restoreVehicle, _restoreTool);
    }

    private string OpenFieldName() => _state.Field.ActiveField?.Name ?? "";

    // The test ended: the profiles it loaded are put back, and the U-turn skip it set where it is not kept per field then (it
    // would carry over to the next field, as the official app's); neither while AutoSteer is on or a real tractor moves
    // (the profiles change the steering and the sections, the skip the U-turns): the operator is told what to put back.
    private void PutBack(HandTestRun run)
    {
        Cancel();
        PutSkipBack(run);
        if (run.RestoreVehicle.Length == 0 && run.RestoreTool.Length == 0) return;
        string vehicle = run.RestoreVehicle.Length > 0 ? run.RestoreVehicle : _store.ActiveVehicleProfileName;
        string tool = run.RestoreTool.Length > 0 ? run.RestoreTool : _store.ActiveToolProfileName;
        if (vehicle == _store.ActiveVehicleProfileName && tool == _store.ActiveToolProfileName) return;
        if (Hold() is var hold && hold != HandTestHold.None)
        {
            _toast($"Profiles not put back {HoldWhile(hold)}: load {vehicle} and {tool} yourself");
            return;
        }
        var why = AgOpenWeb.Services.Profile.ProfilePicker.Apply(_store, _config, "profile.load", vehicle + "\t" + tool);
        _toast(why is null ? $"Profiles put back: {vehicle} and {tool}" : "Profiles not put back: " + why);
    }

    /// <summary>
    /// The operator said to put back the profiles a test the app stopped during had loaded over (the window's offer at
    /// start, <see cref="HandTestService.Stranded"/>): as at a test's end, not while AutoSteer is on, the app drives the
    /// steering or a real tractor moves. Not while a test is being done (it may have set them).
    /// </summary>
    public void PutBackStranded()
    {
        if (_tests.Running is not null || _tests.Stranded is not { } st) return;
        string vehicle = st.Vehicle.Length > 0 ? st.Vehicle : _store.ActiveVehicleProfileName;
        string tool = st.Tool.Length > 0 ? st.Tool : _store.ActiveToolProfileName;
        if (vehicle == _store.ActiveVehicleProfileName && tool == _store.ActiveToolProfileName)
        {
            _tests.ForgetStranded();
            _toast($"The profiles in use are {vehicle} and {tool} already");
            return;
        }
        if (Hold() is var hold && hold != HandTestHold.None)
        {
            _toast($"Profiles not put back {HoldWhile(hold)}: Put Them Back again when it is not");
            return;
        }
        var why = AgOpenWeb.Services.Profile.ProfilePicker.Apply(_store, _config, "profile.load", vehicle + "\t" + tool);
        if (why is not null) { _toast("Profiles not put back: " + why); return; }
        _tests.ForgetStranded();
        _toast($"Profiles put back: {vehicle} and {tool}");
    }

    private void PutSkipBack(HandTestRun run)
    {
        if (_restoreSkip is not { } was || was.Test != run.Id) return;
        _restoreSkip = null;
        if (_vm.UTurnSkipMode == was.Mode && _vm.UTurnSkipRows == was.Rows) return;
        // Decided by the setting now, not when the test set the skip (Sourcery on fork #529): kept per field when the
        // test set it and not now (Fork Extras switched meanwhile), the test's skip would carry over to the next field.
        if (_store.ForkExtras.IsOn(ForkExtra.UTurnSkipPerField))
        {
            if (was.PerField) return; // each field keeps its own, as when the test set it: the copy keeps the test's
            // Kept per field now and not when the test set it: a tap would write the skip into the open field's own
            // file, which may be another field than the test's copy (Sourcery on fork #488).
            _toast($"U-turn skip not put back: it is kept per field now, so each field has its own; set it to {new HandTestSkip((HandTestSkipMode)was.Mode, was.Rows).Text} yourself where you want it");
            return;
        }
        if (Hold() is var hold && hold != HandTestHold.None)
        {
            _toast($"U-turn skip not put back {HoldWhile(hold)}: set it to {new HandTestSkip((HandTestSkipMode)was.Mode, was.Rows).Text} yourself");
            return;
        }
        for (int i = 0; i < 3 && _vm.UTurnSkipMode != was.Mode; i++) _vm.ToggleUTurnSkipRowsCommand?.Execute(null);
        for (int i = 0; i <= HandTestSkip.MaxRows && _vm.UTurnSkipRows != was.Rows; i++) _vm.CycleUTurnSkipRowsCommand?.Execute(null);
    }

    private static string HoldWhile(HandTestHold hold) => hold switch
    {
        HandTestHold.AutoSteerOn => "while AutoSteer is on",
        HandTestHold.SteeringDriven => "while the app drives the steering",
        _ => "while the tractor moves",
    };

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The folder the fields are in, as Field Operations reads it.</summary>
    public static string FieldsRoot(ISettingsService settings)
    {
        var dir = settings.Settings.FieldsDirectory;
        return string.IsNullOrWhiteSpace(dir) ? Path.Combine(AppDataRoot.Documents, "Fields") : dir;
    }
}
