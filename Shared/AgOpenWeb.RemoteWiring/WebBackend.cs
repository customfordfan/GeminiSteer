// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading.Tasks;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace AgOpenWeb.RemoteWiring;

/// <summary>
/// The platform-agnostic guidance backend: load persisted state, construct the single
/// <see cref="MainViewModel"/> (which starts the 100 Hz control loop + render-pull / status
/// timers), start the embedded <see cref="AgOpenWeb.RemoteServer.RemoteServerHost"/>, and wire
/// its command handler + projectors to the VM. The browser/WebView at http://&lt;host&gt;:5174
/// is the UI on every head — there is no native UI.
///
/// Each platform supplies a fully-built <see cref="IServiceProvider"/> (its own
/// AddAgOpenWebServices, with a <c>HostLoopDispatcher</c> registered as
/// <see cref="IUiDispatcher"/>/<see cref="IUiTimerFactory"/> and <c>NullMapService</c> as
/// <see cref="IMapService"/>) plus an <see cref="IBoundaryImageryCapture"/>. The Desktop daemon
/// wraps this in a generic host for systemd/Windows-Service lifetime; the WebView launcher and
/// the mobile heads call it directly and own their own shutdown.
/// </summary>
public sealed class WebBackend
{
    /// <summary>The embedded server (status readouts: Port, ClientCount). Set after <see cref="StartAsync"/>.</summary>
    public AgOpenWeb.RemoteServer.RemoteServerHost Server { get; private set; } = null!;

    /// <summary>The single control-brain VM the server reads + commands. Set after <see cref="StartAsync"/>.</summary>
    public MainViewModel ViewModel { get; private set; } = null!;

    /// <summary>
    /// Load settings/config/persistent state, build the VM, start + wire the RemoteServer.
    /// The provider must already be built and have its cross-service refs wired
    /// (see <see cref="WireCrossServices"/>, called here). Returns once the server is bound.
    /// </summary>
    public static async Task<WebBackend> StartAsync(IServiceProvider sp, IBoundaryImageryCapture imageryCapture)
    {
        // Persisted settings → ConfigurationStore, then app config + persistent state.
        // Slow-work reporting on the host loop (#169) once logging is available.
        if (sp.GetService<IUiDispatcher>() is AgOpenWeb.Services.Threading.HostLoopDispatcher hostLoop)
            hostLoop.Logger = sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("HostLoop");
        // Listening to the store before the first file is read into it: a value appsettings.json
        // holds that the store refuses is logged and told too (#1098).
        sp.GetRequiredService<Services.SettingRefusalReporter>();
        sp.GetRequiredService<ISettingsService>().Load();
        var configService = sp.GetRequiredService<IConfigurationService>();
        configService.LoadAppSettings();
        sp.GetRequiredService<IPersistentStateService>().Load();

        WireCrossServices(sp);

        // Construct the single MainViewModel (it subscribes), then start the services: on the
        // host loop, where the view model's state lives.
        var vm = await CreateViewModelOnHostLoopAsync(sp).ConfigureAwait(false);

        // Start the embedded browser server, then wire its command handler + projectors.
        var server = new AgOpenWeb.RemoteServer.RemoteServerHost();
        // Browsers arriving and leaving, and why, in the app's log (the bug report dump's logs.txt).
        if (sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("AgOpenWeb.RemoteServer.Browsers") is { } browserLog)
            server.BrowserLog = line => Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(browserLog, "{Line}", line);
        await server.StartAsync(
            sp.GetRequiredService<ApplicationState>(),
            sp.GetRequiredService<ICoverageMapService>(),
            sp.GetRequiredService<ISectionControlService>(),
            sp.GetRequiredService<IToolPositionService>(),
            sp.GetRequiredService<ConfigurationStore>(),
            sp.GetRequiredService<IJobService>(),
            sp.GetRequiredService<IConfigurationService>(),
            sp.GetRequiredService<IAutoSteerService>(),
            sp.GetRequiredService<ISmartWasCalibrationService>(),
            sp.GetRequiredService<IUdpCommunicationService>(),
            sp.GetRequiredService<INtripProfileService>(),
            sp.GetRequiredService<IFieldService>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<IVehicleProfileService>(),
            sp.GetRequiredService<IPersistentStateService>(),
            sp.GetService<INtripClientService>()).ConfigureAwait(false);

        // Wire on the host loop so the command handler runs serialized with the render-pull /
        // status timers, exactly as the Avalonia UI thread did in the old windowed build.
        sp.GetRequiredService<IUiDispatcher>().Post(() =>
            RemoteServerWiring.Wire(server, vm, sp, configService, imageryCapture));

        return new WebBackend { Server = server, ViewModel = vm };
    }

    /// <summary>
    /// <see cref="CreateViewModel"/> on the host loop (<see cref="IUiDispatcher"/>), from whatever
    /// thread starts the backend. The view model's start begins its module status loop (the
    /// hello, the module and GPS checks, the module-lost and GPS-lost alarms, every 100 ms), which
    /// continues wherever its awaits resume: on the host loop only if it was started there. The
    /// heads start the backend on their start-up thread (iOS from the thread pool), so the loop
    /// ran on the thread pool beside the host loop, writing the view model's state from there.
    /// The harness rigs already built it on the host loop.
    /// </summary>
    public static async Task<MainViewModel> CreateViewModelOnHostLoopAsync(IServiceProvider sp)
    {
        MainViewModel vm = null!;
        await sp.GetRequiredService<IUiDispatcher>().InvokeAsync(() => vm = CreateViewModel(sp)).ConfigureAwait(false);
        return vm;
    }

    /// <summary>
    /// Build the view model, then start the services and the view model, in this order: what
    /// the view model listens to is subscribed before a service sends its first event. The
    /// order of the starts is the one the view model's constructor had. Called on the host loop,
    /// by <see cref="StartAsync"/> (through <see cref="CreateViewModelOnHostLoopAsync"/>) and by
    /// the harness rigs; after <see cref="WireCrossServices"/>.
    /// </summary>
    public static MainViewModel CreateViewModel(IServiceProvider sp)
    {
        var vm = sp.GetRequiredService<MainViewModel>();
        StartServices(sp, vm);
        return vm;
    }

    /// <summary>The services' starts, in the order the view model's constructor had them, then
    /// the view model's own (<see cref="MainViewModel.Start"/>), which waits for the UDP port.
    /// Stopped in reverse by <see cref="StopServices"/>.</summary>
    public static void StartServices(IServiceProvider sp, MainViewModel vm)
    {
        sp.GetRequiredService<IBatteryService>().Start();
        sp.GetRequiredService<IAutoSteerService>().Start(); // Enable zero-copy GPS pipeline
        sp.GetRequiredService<IGpsPipelineService>().Start(); // the background GPS processing pipeline
        // The U-turn planner's code run once on a field of its own, on a thread of its own, so the first turn
        // looked for in a field is planned as quickly as the next ones (fork only; YouTurnWarmUp). It never throws,
        // and its one line in the log says how many turns it planned and how long it took.
        Services.YouTurn.YouTurnWarmUp.Start(
            sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("YouTurnWarmUp"));
        sp.GetService<ISteerMachineLoopService>()?.Start(); // the 100 Hz control loop (#313)
        // Chart data collection from the start, so a chart opened mid-session shows recent
        // history (rolling buffers of a few hundred points).
        sp.GetRequiredService<IChartDataService>().Start();
        sp.GetRequiredService<RenderPose>().Start(); // the map's pose between fixes, as the view model's start began
        if (sp.GetService<Services.Fields.LowObstacleService>() is { } lowObstacles)
        {   // what the operator is told about low obstacles (a ditch; fork only), as a toast like the view model's
            lowObstacles.Notice += vm.ReportFailure;
            lowObstacles.Start();
        }
        if (sp.GetService<Services.Headland.PerImplementService>() is { } perImplement)
        {   // each implement's own headland, skip and line in a field (fork only): told as a toast, asked in the view
            // model's dialog, read again by the view model when another implement's are put in the field's files, a
            // headland offered once the field is loaded
            perImplement.Notice += vm.ReportFailure;
            perImplement.Ask += vm.ShowConfirmationDialog;
            perImplement.Changed += vm.ReloadForImplement;
            vm.FieldFullyLoaded += perImplement.OnFieldLoaded;
            perImplement.Start();
        }
        if (sp.GetService<Services.Track.LineNudgeQuestionService>() is { } lineNudge)
        {   // a line chosen with a nudge nobody may have made (fork only): asked in the view model's dialog once nothing
            // else is shown (so after the headland offered above), the nudge removed by the view model's own reset
            lineNudge.Ask += vm.ShowConfirmationDialog;
            lineNudge.Notice += vm.ReportFailure;
            if (vm.ResetNudgeCommand is { } resetNudge) lineNudge.ResetNudge += resetNudge.Execute;
            lineNudge.Start();
        }
        // Where the implement's rows ran, kept by job, and SureTrack, which makes its lines from them
        sp.GetService<Services.Track.JobStripsService>()?.Start();
        sp.GetService<AgOpenWeb.ViewModels.SureTrack.SureTrackController>()?.Start();
        // The implement's GPS (fork only): its 5 Hz look at its setting, after the pipeline whose fixes it is put
        // beside and before the view model's own start, as when the view model's status tick did it.
        var implementGps = sp.GetRequiredService<Services.Implement.ImplementGpsService>();
        implementGps.Start();
        if (sp.GetService<Services.Implement.ImplementReceiverHold>() is { } hold)
        {   // AutoSteer and the sections off while its position cannot be used; after it, whose look it reads
            JoinReceiverHold(hold, vm, sp.GetRequiredService<ISectionControlService>());
            hold.Notice += vm.ReportFailure;
            hold.Start();
        }
        // The base of corrections that come by radio (fork only), for the distance to it: its 1 Hz look at where the
        // positions come from. A rig without it shows a dash.
        sp.GetService<Services.Gps.RadioCorrectionsService>()?.Start();
        if (sp.GetService<Services.Implement.ImplementSteerService>() is { } implementSteer)
        {   // steering for the implement (fork only, phase 8): its settings to the GPS cycle, its stops told as toasts
            implementSteer.Notice += vm.ReportFailure;
            implementSteer.Start();
        }
        if (sp.GetService<Services.Implement.TemporaryTuningService>() is { } tuning)
        {   // TEMPORARY (Docs/TEMPORARY_TUNING.md): the tuning page and the live feed
            tuning.Notice += vm.ReportFailure;
            tuning.Start();
        }
        // The simulator always drives with realistic roll, pitch and side draft (phase 7b; fork only; it was a tick
        // box on the simulator bar, off at every start). Its implement's board sends its sentences to the implement's GPS,
        // as a board on UDP 9990 does. A rig without the simulator has none.
        var simulator = sp.GetService<IGpsSimulationService>();
        if (simulator != null)
        {
            simulator.IsRealistic = true;
            if (sp.GetService<Models.State.ApplicationState>() is { } state) state.Simulator.IsRealistic = simulator.IsRealistic;
            implementGps.AttachSimulator(simulator); // its sentences, stamped with the time-lapse's fix instants
        }
        // The tractor's roll zero by turning round (fork only): it follows the tractor's GPS, and looks at the fixes only
        // while the steer wizard's Roll step or the Tractor Roll Zero card (Tools › Roll Correction, Vehicle › Roll) is
        // shown. A rig without it has none.
        sp.GetService<Services.AutoSteer.TractorRollTurnZeroService>()?.Start();
        // Each implement's own steer angle in work (fork only): its 10 Hz step reads the work switch the view model sets
        // at each GPS cycle and hands AutoSteer the angle to add. A rig without it adds none.
        sp.GetService<Services.AutoSteer.SteerTrimService>()?.Start();
        sp.GetService<Services.HandTests.HandTestService>()?.Start(); // reads the hand test pack and results (fork only; a rig without it has none)
        // The machine pictures users imported (fork only): read from the data folder before the web server lists them in
        // its first Config frame. A rig without it has none.
        sp.GetService<Services.MachinePictures.MachinePictureService>()?.Start();
        // The fork extras switched off on this computer (fork only): before the web server starts the virtual terminal
        // and greets a browser with the features it runs. A rig without it runs every extra.
        sp.GetService<Services.Extras.ForkExtrasService>()?.Start();
        // The installer lock (fork only): its file read before a screen can send a command. A rig without it locks
        // nothing.
        sp.GetService<Services.InstallerLock.InstallerLockService>()?.Start();
        // The restore points (fork only): read from the data folder, and the day's point made, after the settings and
        // profiles are loaded. A rig without it keeps none.
        sp.GetService<Services.RestorePoints.RestorePointService>()?.Start();
        // The calibration history of the vehicle profile in use, after the profiles are loaded (fork only; a rig
        // without it keeps none).
        sp.GetService<Services.Calibration.CalibrationHistoryService>()?.Start();
        if (sp.GetService<Services.GpsOut.GpsOutService>() is { } gpsOut)
        {   // GPS_Out started with the app when ticked (fork only, Windows only); what it says as a toast
            gpsOut.Notice += vm.ReportFailure;
            gpsOut.Start();
        }
        // The whole day's logs (fork only): its writer takes the GPS cycles and the log's lines once a second, the log
        // from its first line, so where it starts makes no difference. A rig without it writes none.
        sp.GetService<Services.Logging.DayLogService>()?.Start();
        vm.Start(sp.GetRequiredService<IUdpCommunicationService>().StartAsync());
    }

    /// <summary>What the hold on work without the implement's receiver looks at and switches off: AutoSteer, both section
    /// masters and every section whose own button is not Off, by the commands a screen uses.</summary>
    internal static void JoinReceiverHold(Services.Implement.ImplementReceiverHold hold, MainViewModel vm,
        ISectionControlService sections)
    {
        bool AnySectionOn()
        {
            foreach (var s in sections.SectionStates)
                if (s.ButtonState != SectionButtonState.Off) return true;
            return false;
        }
        hold.IsWorking = () => vm.IsAutoSteerEngaged || vm.IsManualSectionMode || vm.IsSectionMasterOn || AnySectionOn();
        hold.TurnOff = reason =>
        {
            if (vm.IsAutoSteerEngaged) vm.ToggleAutoSteerCommand?.Execute(reason);
            if (vm.IsManualSectionMode) vm.ToggleManualModeCommand?.Execute(null);
            if (vm.IsSectionMasterOn) vm.ToggleSectionMasterCommand?.Execute(null);
            if (AnySectionOn()) sections.SetAllSections(SectionButtonState.Off);
        };
    }

    /// <summary>
    /// The backend's stop, when its web server stops: the reverse of <see cref="StartServices"/>.
    /// The view model's background loops end first (the module checks), then a roll zero by turning round under way (the
    /// implement's, then the tractor's), so its record reaches the calibration history before that stops (fork only), then
    /// the fork's two: the implement's GPS
    /// (its port and its day's file closed) and the low obstacles' notice; then chart collection, the control loop
    /// (it waits up to 1 s for its last tick), the GPS pipeline, AutoSteer and the battery
    /// reader. The UDP port is closed when the provider is disposed, as before; the control loop
    /// and the battery reader are disposed then too, a second stop that does nothing.
    /// </summary>
    public static void StopServices(IServiceProvider sp, MainViewModel vm)
    {
        vm.StopBackgroundLoops();
        // a roll zero by turning round under way ends with its record before the history stops following the store
        sp.GetRequiredService<Services.Implement.ImplementGpsService>().EndRollZeroTurn(TimeSpan.FromSeconds(2));
        sp.GetService<Services.AutoSteer.TractorRollTurnZeroService>()?.Stop(TimeSpan.FromSeconds(2)); // the tractor's too
        if (sp.GetService<Services.GpsOut.GpsOutService>() is { } gpsOut)
        {   // the GPS_Out this app started asked to close, as AgIO does on exit (fork only)
            gpsOut.Stop();
            gpsOut.Notice -= vm.ReportFailure;
        }
        sp.GetService<Services.Calibration.CalibrationHistoryService>()?.Stop();
        sp.GetService<Services.AutoSteer.SteerTrimService>()?.Stop(); // nothing added any more (fork only)
        sp.GetService<Services.Extras.ForkExtrasService>()?.Stop(); // no longer follows the store's choice (fork only)
        sp.GetService<Services.RestorePoints.RestorePointService>()?.Stop(); // no day's point looked for (fork only)
        sp.GetService<Services.Implement.TemporaryTuningService>()?.Stop(); // TEMPORARY
        if (sp.GetService<Services.Implement.ImplementSteerService>() is { } implementSteer)
        {   // its timer stopped, what was learned saved, its toasts let go of this view model
            implementSteer.Stop();
            implementSteer.Notice -= vm.ReportFailure;
        }
        var implementGps = sp.GetRequiredService<Services.Implement.ImplementGpsService>();
        var simulator = sp.GetService<IGpsSimulationService>();
        if (simulator != null) implementGps.DetachSimulator(simulator);
        if (sp.GetService<Services.Implement.ImplementReceiverHold>() is { } hold)
        {   // let go of this view model before the receiver it looks at stops
            hold.Stop();
            hold.Notice -= vm.ReportFailure;
            hold.IsWorking = null;
            hold.TurnOff = null;
        }
        implementGps.Stop();
        sp.GetService<Services.Gps.RadioCorrectionsService>()?.Stop(); // its port let go (fork only)
        sp.GetService<Services.Fields.FieldProgressService>()?.Stop(); // its 1 s timer (fork only)
        sp.GetService<AgOpenWeb.ViewModels.SureTrack.SureTrackController>()?.Stop(); // lets go of this view model and the GPS cycle
        sp.GetService<Services.Track.JobStripsService>()?.Stop(); // the rows under way written to the job
        if (sp.GetService<Services.Track.LineNudgeQuestionService>() is { } lineNudge)
        {   // let go of this view model, which StartServices joined it to
            lineNudge.Stop();
            if (vm.ResetNudgeCommand is { } resetNudge) lineNudge.ResetNudge -= resetNudge.Execute;
            lineNudge.Notice -= vm.ReportFailure;
            lineNudge.Ask -= vm.ShowConfirmationDialog;
        }
        if (sp.GetService<Services.Headland.PerImplementService>() is { } perImplement)
        {   // let go of this view model, which StartServices joined it to
            perImplement.Stop();
            vm.FieldFullyLoaded -= perImplement.OnFieldLoaded;
            perImplement.Changed -= vm.ReloadForImplement;
            perImplement.Ask -= vm.ShowConfirmationDialog;
            perImplement.Notice -= vm.ReportFailure;
        }
        if (sp.GetService<Services.Fields.LowObstacleService>() is { } lowObstacles)
        {   // its tick stopped and its notice let go of this view model, which StartServices joined it to
            lowObstacles.Stop();
            lowObstacles.Notice -= vm.ReportFailure;
        }
        sp.GetRequiredService<IChartDataService>().Stop();
        sp.GetService<ISteerMachineLoopService>()?.Stop();
        sp.GetRequiredService<IGpsPipelineService>().Stop();
        sp.GetRequiredService<IAutoSteerService>().Stop();
        sp.GetRequiredService<IBatteryService>().Stop();
        // Last, so the day's log has what the stop wrote: it writes what is left and closes its files (fork only).
        sp.GetService<Services.Logging.DayLogService>()?.Stop();
    }

    /// <summary>Wire cross-referencing services after the container is built: the
    /// AutoSteerService into UdpCommunicationService for the zero-copy GPS→steering path, the
    /// services AutoSteer reads, the control tick's work into the control loop and the loop's rate
    /// into section control.
    /// Replaces the per-platform <c>WireUpServices()</c> DI extensions; services are joined
    /// here, where they are built, not by casts in the view model.</summary>
    public static void WireCrossServices(IServiceProvider sp)
    {
        // Listening to the store before the view model's start loads the profiles (StartAsync
        // already has it, before appsettings.json): a value refused at startup is logged and told (#1098).
        sp.GetRequiredService<Services.SettingRefusalReporter>();
        var udp = sp.GetRequiredService<IUdpCommunicationService>() as UdpCommunicationService;
        udp?.SetAutoSteerService(sp.GetRequiredService<IAutoSteerService>());
        (sp.GetRequiredService<IAutoSteerService>() as Services.AutoSteer.AutoSteerService)?.SetTramLineService(sp.GetRequiredService<ITramLineService>());
        (sp.GetRequiredService<IAutoSteerService>() as Services.AutoSteer.AutoSteerService)?.SetToolPositionService(sp.GetRequiredService<IToolPositionService>());
        (sp.GetRequiredService<IAutoSteerService>() as Services.AutoSteer.AutoSteerService)?.SetSmartWasService(sp.GetRequiredService<ISmartWasCalibrationService>());
        if (sp.GetService<ISteerMachineLoopService>() is { } controlLoop)
        {
            // The control tick's work (ControlTick), joined before the loop starts, as the view
            // model's handler was in its constructor.
            controlLoop.Ticked += sp.GetRequiredService<Services.Pipeline.ControlTick>().Run;
            // the guards of the GPS cycle look at the implement where its own GPS puts it (fork only): the tick's holder
            if (sp.GetRequiredService<IGpsPipelineService>() is Services.Pipeline.GpsPipelineService guardPipeline)
                guardPipeline.ImplementHeading = sp.GetRequiredService<Services.Pipeline.ControlTick>().ImplementHeading;
            // TickHz is on the concrete SectionControlService, not the
            // interface (it's an internal-tuning concern, not a contract).
            if (sp.GetRequiredService<ISectionControlService>() is Services.Section.SectionControlService scsConcrete)
                scsConcrete.TickHz = controlLoop.FrequencyHz;
        }
        // Steering the tractor for the implement (Claudesteer UI bridged to GeminiSteer's MPC/Kalman/Sparse-GP engine).
        if (sp.GetService<Services.Implement.ImplementSteerService>() is { } implementSteer)
        {
            if (sp.GetRequiredService<IGpsPipelineService>() is Services.Pipeline.GpsPipelineService pipeline)
                pipeline.ImplementSteer = implementSteer.Link;
            sp.GetRequiredService<Services.Implement.ImplementGpsService>().SteerLink = implementSteer.Link;
        }
    }
}
