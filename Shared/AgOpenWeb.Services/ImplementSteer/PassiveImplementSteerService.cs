// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.ImplementSteer;

/// <summary>
/// Dedicated supervisor service managing Passive Implement Steering on AB lines and curves:
/// coordinates <see cref="ImplementStateEstimator"/>, <see cref="RigSlipLearner"/>,
/// <see cref="ImplementLineMpcController"/>, per-(Vehicle, Tool) <see cref="ImplementPairingProfile"/>
/// persistence, and <see cref="FieldTerrainGrid"/> + <see cref="TerrainMapHealer"/> lifecycle.
///
/// <para><b>Thread:</b> Steady-state estimation, learning, and MPC solves execute on the single-writer
/// GPS pipeline worker thread under <c>_syncLock</c> with zero per-fix heap allocations. Lifecycle
/// events (field open/close, vehicle/tool profile swaps, periodic persistence timer) acquire the same
/// lock off the hot path; <see cref="GetTelemetrySnapshot"/> reads a volatile immutable reference
/// lock-free on the UI / broadcast projector thread with zero disk I/O.</para>
/// </summary>
public sealed class PassiveImplementSteerService : IPassiveImplementSteerService, IDisposable
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const int PeriodicSaveIntervalMs = 30_000;

    public const string MissingImplementReceiverReason =
        "AutoSteer disengaged - implement GPS receiver required for jointed implement";
    public const string WaitingForImplementFixReason =
        "AutoSteer disengaged - waiting for valid implement RTK GPS fix";
    public const string LostImplementFixReason =
        "AutoSteer disengaged - implement GPS fix lost (> 0.3 s)";
    public const string MissingTractorRtkReason =
        "AutoSteer disengaged - tractor RTK fix required for implement steering";
    public const string LostTractorRollReason =
        "AutoSteer disengaged - tractor roll correction lost or out of bounds";
    public const string LostDedicatedImplementRollReason =
        "AutoSteer disengaged - dedicated implement roll sensor lost or out of bounds";
    public const string TongueGeometryMismatchReason =
        "AutoSteer disengaged - implement tongue geometry residual exceeded safety bound";
    public const string ExcessiveArticulationReason =
        "AutoSteer disengaged - excessive implement hitch articulation";
    public const string RunawayWorkingPointErrorReason =
        "AutoSteer disengaged - runaway implement working-point cross-track error";
    public const string ReverseNotSupportedReason =
        "AutoSteer disengaged - passive implement steering requires forward travel";
    public const string BorrowedRollWarningMessage =
        "Warning: no dedicated implement roll sensor — borrowing tractor-track roll (reduced side-hill accuracy)";

    private readonly ConfigurationStore _configStore;
    private readonly IConfigurationService _configService;
    private readonly IFieldService _fieldService;
    private readonly IImplementReceiverService _implementReceiverService;
    private readonly IAutoSteerService _autoSteerService;
    private readonly ILogger<PassiveImplementSteerService> _logger;

    private readonly object _syncLock = new();
    private readonly OffsetPassCache _offsetPasses = new();

    // Monotonic clock fallback when inbound GpsData lacks UtcEpochMs
    private readonly long _anchorUtcEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly long _anchorStopwatchTicks = Stopwatch.GetTimestamp();
    private long _lastTractorEpochMs;
    private double _lastTractorDtSec = 0.10;

    private KinematicChainConfig _chainConfig;
    private ImplementEstimatorOptions _estimatorOptions;
    private ImplementStateEstimator _estimator;
    private RigSlipLearner _learner;
    private ImplementLineMpcController _mpcController;

    private string _activeVehicleProfile = string.Empty;
    private string _activeToolProfile = string.Empty;
    private string _activePairingDisplay = string.Empty;

    private ITerrainSurface? _terrainSurface;
    private FieldTerrainGrid? _fieldTerrainGrid;
    private string? _activeFieldDirectory;
    private double _activeFieldOriginLat;
    private double _activeFieldOriginLon;
    private int _lastSavedHealedStampCount;

    private long _lastConsumedImplSequence;
    private int _latestImplFixQuality;
    private double _lastCommandedSteerDeg;
    private long _lastMpcSolveEpochMs;
    private ImplementMpcSolveResult _lastMpcResult;
    private double _latestWorkingPointErrorM;
    private double _latestTractorCrossTrackM;

    // Pre- cycle fault flags captured during UpdateCycle for deterministic reason reporting
    private bool _tractorRtkValidThisCycle;
    private bool _tractorRollValidThisCycle;
    private bool _isReverseThisCycle;
    private bool _wasAutoSteerEngagedLastCycle;

    // Zero-allocation GuidanceLinePreview cache for steady-state pass tracking
    private GuidanceLinePreview? _cachedLinePreview;
    private TrackModel? _cachedSourceTrack;
    private List<Vec3>? _cachedSourcePoints;
    private int _cachedSourcePointsCount;
    private double _cachedDistAway = double.NaN;
    private double _cachedUTurnRadius = double.NaN;
    private bool _cachedExtendCurve;
    private bool _cachedIsClosed;
    private bool _cachedHasLine;

    // Curve-tightness warning throttle
    private DateTime _lastCurveLimitWarning = DateTime.MinValue;
    private int _lastWarnedPassNumber = int.MinValue;

    // Pairing persistence tracking
    private int _lastObservedAcceptedWindows;
    private int _lastPersistedAcceptedWindows;
    private bool _pairingDirty;
    private bool _borrowedRollWarnedThisSession;
    private volatile bool _rigConfigDirty = true;
    private string _lastDisengageReason = string.Empty;

    private readonly record struct PublishedState(
        KinematicChainConfig ChainConfig,
        ImplementEstimatorSnapshot EstimatorSnapshot,
        ImplementMpcSolveResult LastMpcResult,
        PassiveImplementSteerTelemetry Telemetry);

    private PublishedState _published;
    private int _publishVersion;

    private Timer? _periodicSaveTimer;
    private bool _isStarted;
    private bool _isDisposed;

    public KinematicChainConfig ChainConfig => ReadPublished().ChainConfig;

    public ImplementEstimatorSnapshot CurrentEstimatorSnapshot => ReadPublished().EstimatorSnapshot;

    public ImplementMpcSolveResult LastMpcResult => ReadPublished().LastMpcResult;

    public PassiveImplementSteerService(
        ConfigurationStore configStore,
        IConfigurationService configService,
        IFieldService fieldService,
        IImplementReceiverService implementReceiverService,
        IAutoSteerService autoSteerService,
        ILogger<PassiveImplementSteerService>? logger = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fieldService = fieldService ?? throw new ArgumentNullException(nameof(fieldService));
        _implementReceiverService = implementReceiverService ?? throw new ArgumentNullException(nameof(implementReceiverService));
        _autoSteerService = autoSteerService ?? throw new ArgumentNullException(nameof(autoSteerService));
        _logger = logger ?? NullLogger<PassiveImplementSteerService>.Instance;

        _chainConfig = BuildChainConfig(_configStore);
        _estimatorOptions = BuildEstimatorOptions(_configStore, _chainConfig.LinkageType, _implementReceiverService.ActiveSourceMode);
        _estimator = new ImplementStateEstimator(_chainConfig, _estimatorOptions);
        _learner = new RigSlipLearner(_chainConfig);
        _mpcController = new ImplementLineMpcController(_chainConfig);

        LoadActivePairingLocked();
        if (_fieldService.ActiveField is { } initialField)
        {
            ApplyFieldChangeLocked(initialField);
        }

        _configStore.ProfileLoaded += OnStoreProfileLoadedOrSaved;
        _configStore.ProfileSaved += OnStoreProfileLoadedOrSaved;
        _configStore.Vehicle.PropertyChanged += OnRigGeometryPropertyChanged;
        _configStore.Tool.PropertyChanged += OnRigGeometryPropertyChanged;
        _configStore.Connections.PropertyChanged += OnConnectionPropertyChanged;
        _fieldService.ActiveFieldChanged += OnActiveFieldChanged;

        _rigConfigDirty = false;
        PublishLocked();
    }

    public void Start()
    {
        if (_isDisposed || _isStarted) return;
        _isStarted = true;
        _implementReceiverService.Start();
        _periodicSaveTimer = new Timer(OnPeriodicSaveTimerTick, null, PeriodicSaveIntervalMs, PeriodicSaveIntervalMs);
    }

    public void Stop()
    {
        if (!_isStarted) return;
        _isStarted = false;
        _periodicSaveTimer?.Dispose();
        _periodicSaveTimer = null;
        FlushPersistence();
        _implementReceiverService.Stop();
    }

    public void SetTerrainSurface(ITerrainSurface? surface)
    {
        lock (_syncLock)
        {
            _terrainSurface = surface;
            _fieldTerrainGrid = surface as FieldTerrainGrid;
            _lastSavedHealedStampCount = _fieldTerrainGrid?.HealedStampCount ?? 0;
            _estimator.MapCheckService.Reset();
            _estimator.MapHealer.Reset();
            PublishLocked();
        }
    }

    public void ResetLearnedModel()
    {
        string vehicleName;
        string toolName;
        ImplementPairingProfile freshProfile;

        lock (_syncLock)
        {
            vehicleName = _configStore.ActiveVehicleProfileName;
            toolName = _configStore.ActiveToolProfileName;
            _learner.Reset();
            _estimator.ResetLearnedModel();
            _mpcController.SetActiveSlipCoefficients(
                _estimator.ActiveTractorSlip,
                _estimator.ActiveImplementSlip,
                _estimator.ActiveTankSlip);

            freshProfile = ImplementPairingProfile.CreateDefault(
                vehicleName,
                toolName,
                _chainConfig.LinkageType);
            _configStore.ActiveImplementPairingProfile = freshProfile;
            _lastObservedAcceptedWindows = 0;
            _lastPersistedAcceptedWindows = 0;
            _pairingDirty = false;
            PublishLocked();
        }

        try
        {
            _configService.PairingProfiles.Delete(vehicleName, toolName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PassiveImplementSteer] Failed to delete reset pairing profile: {Message}", ex.Message);
        }
    }

    public void FlushPersistence()
    {
        ImplementPairingProfile? profileToSave = null;
        FieldTerrainGrid? gridToSave = null;
        string? fieldDir = null;
        double originLat = 0.0;
        double originLon = 0.0;

        lock (_syncLock)
        {
            if (_fieldTerrainGrid != null)
            {
                _estimator.FlushMapHealing(_fieldTerrainGrid);
                if (!string.IsNullOrWhiteSpace(_activeFieldDirectory) &&
                    _fieldTerrainGrid.HealedStampCount > _lastSavedHealedStampCount)
                {
                    gridToSave = _fieldTerrainGrid;
                    fieldDir = _activeFieldDirectory;
                    originLat = _activeFieldOriginLat;
                    originLon = _activeFieldOriginLon;
                    _lastSavedHealedStampCount = _fieldTerrainGrid.HealedStampCount;
                }
            }

            if (_pairingDirty && _learner.AcceptedWindows > 0)
            {
                profileToSave = _learner.SaveToProfile(
                    _configStore.ActiveVehicleProfileName,
                    _configStore.ActiveToolProfileName,
                    _configStore.ActiveImplementPairingProfile);
                _configStore.ActiveImplementPairingProfile = profileToSave;
                _lastPersistedAcceptedWindows = _learner.AcceptedWindows;
                _pairingDirty = false;
            }

            PublishLocked();
        }

        if (profileToSave != null)
        {
            try
            {
                _configService.PairingProfiles.Save(profileToSave);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[PassiveImplementSteer] Failed to save pairing profile: {Message}", ex.Message);
            }
        }

        if (gridToSave != null && !string.IsNullOrWhiteSpace(fieldDir))
        {
            try
            {
                gridToSave.SaveToFieldDirectory(fieldDir, originLat, originLon);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[PassiveImplementSteer] Failed to save healed terrain grid: {Message}", ex.Message);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void UpdateCycle(
        GpsData tractorData,
        Position fusedTractorPos,
        LocalPlane? activePlane,
        double antennaE,
        double antennaN,
        double headingRad,
        double filteredTractorRollDeg,
        double driftE,
        double driftN,
        bool isReverse,
        bool autoSteerEngaged)
    {
        if (!_configStore.Tool.IsPassiveSteerEnabled)
        {
            return;
        }

        bool shouldFlushAfterDisengage = false;

        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();

            if (_wasAutoSteerEngagedLastCycle && !autoSteerEngaged)
            {
                _mpcController.Reset();
                _lastCommandedSteerDeg = 0.0;
                _lastMpcSolveEpochMs = 0;
                _borrowedRollWarnedThisSession = false;
                shouldFlushAfterDisengage = _pairingDirty;
            }
            if (autoSteerEngaged && !_wasAutoSteerEngagedLastCycle)
            {
                _lastDisengageReason = string.Empty;
            }
            _wasAutoSteerEngagedLastCycle = autoSteerEngaged;

            _isReverseThisCycle = isReverse;
            _tractorRtkValidThisCycle = tractorData.IsValid && tractorData.FixQuality == 4;
            _tractorRollValidThisCycle = tractorData.RollValid &&
                                         double.IsFinite(filteredTractorRollDeg) &&
                                         Math.Abs(filteredTractorRollDeg) <= _estimatorOptions.MaxPlausibleRollDeg;

            long tractorEpochMs = ResolveTractorEpochMsLocked(tractorData);
            double tractorHeadingRad = ImplementJointGeometry.NormalizeAngle(headingRad);
            double tractorRollRad = _tractorRollValidThisCycle ? filteredTractorRollDeg * DegToRad : 0.0;
            double tractorPitchRad = _tractorRollValidThisCycle && double.IsFinite(tractorData.ImuPitch)
                ? tractorData.ImuPitch * DegToRad
                : 0.0;
            double verticalAntH = _chainConfig.TractorAntennaHeight * Math.Cos(tractorRollRad) * Math.Cos(tractorPitchRad);
            double tractorGroundElev = fusedTractorPos.Altitude - verticalAntH;

            var tractorFix = new SimulatedReceiverFix(
                UtcEpochMs: tractorEpochMs,
                Easting: antennaE,
                Northing: antennaN,
                AltitudeM: fusedTractorPos.Altitude,
                GroundElevationM: tractorGroundElev,
                HeadingRad: tractorHeadingRad,
                RollRad: tractorRollRad,
                PitchRad: tractorPitchRad,
                SpeedMs: fusedTractorPos.Speed,
                IsRtkFixed: _tractorRtkValidThisCycle,
                RollSource: _tractorRollValidThisCycle ? ImplementRollSource.Sensor : ImplementRollSource.None);

            double? tractorYawRadS = (tractorData.ImuValid &&
                                      Math.Abs(tractorData.ImuYawRate - (-103.8)) > 0.1 &&
                                      Math.Abs(tractorData.ImuYawRate) < 120.0)
                ? tractorData.ImuYawRate * DegToRad
                : null;

            double? wasAngleDeg = null;
            if ((DateTime.UtcNow - _autoSteerService.LastSteerDataUtc).TotalSeconds <= 1.5)
            {
                wasAngleDeg = _autoSteerService.LastSteerData.ActualSteerAngle;
            }

            bool rxEnabled = _implementReceiverService.ActiveSourceMode != ImplementReceiverSourceMode.Disabled;
            Span<ImplementGpsPacket> implPackets = stackalloc ImplementGpsPacket[16];
            int implCount = rxEnabled
                ? _implementReceiverService.DrainNewPackets(ref _lastConsumedImplSequence, implPackets)
                : 0;

            // Feed all implement fixes that arrived at or before tractorEpochMs in chronological order
            int idx = 0;
            while (idx < implCount && implPackets[idx].UtcEpochMs <= tractorEpochMs)
            {
                FeedImplementPacketLocked(in implPackets[idx], activePlane, driftE, driftN);
                idx++;
            }

            _estimator.UpdateTractorFix(
                tractorFix,
                commandedSteerAngleDeg: _lastCommandedSteerDeg,
                wheelAngleSensorDeg: wasAngleDeg,
                tractorImuYawRateRadS: tractorYawRadS,
                terrainMap: _terrainSurface);

            // Feed any implement fixes stamped slightly ahead of tractorEpochMs
            while (idx < implCount)
            {
                FeedImplementPacketLocked(in implPackets[idx], activePlane, driftE, driftN);
                idx++;
            }

            var snap = _estimator.Current;
            if (!isReverse)
            {
                _learner.Observe(in snap, _estimator, _mpcController);
                if (_learner.AcceptedWindows != _lastObservedAcceptedWindows)
                {
                    _lastObservedAcceptedWindows = _learner.AcceptedWindows;
                    _pairingDirty = true;
                }
            }
            else
            {
                _learner.ResetWindow();
            }

            PublishLocked();
        }

        if (shouldFlushAfterDisengage)
        {
            FlushDirtyPairingOnly();
        }
    }

    public bool TryCheckEngagedSafetyFault(out string disengageReason)
    {
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            if (TryEvaluatePreSolveSafetyFaultLocked(out disengageReason))
            {
                RecordSafetyDisengageLocked(disengageReason);
                PublishLocked();
                return true;
            }

            disengageReason = string.Empty;
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public PassiveImplementGuidanceOutcome SolveLineGuidance(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        bool isHeadingSameWay,
        bool isReverse,
        bool youTurnArmedWithPath)
    {
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            _isReverseThisCycle = isReverse;

            if (TryEvaluatePreSolveSafetyFaultLocked(out string safetyFault))
            {
                RecordSafetyDisengageLocked(safetyFault);
                PublishLocked();
                return new PassiveImplementGuidanceOutcome(
                    HasGuidance: false,
                    HasLine: true,
                    ShouldDisengage: true,
                    IsAtEndOfTrack: false,
                    SteerAngleDeg: 0.0,
                    WorkingPointCrossTrackM: 0.0,
                    TractorCrossTrackM: 0.0,
                    DisengageReason: safetyFault,
                    StatusMessage: null);
            }

            var preview = GetOrBuildPassPreviewLocked(
                track,
                passNumber,
                nudgeOffset,
                out bool hasLine,
                out string? curveWarningMessage);

            if (!hasLine || preview == null)
            {
                _lastCommandedSteerDeg = 0.0;
                PublishLocked();
                return new PassiveImplementGuidanceOutcome(
                    HasGuidance: false,
                    HasLine: false,
                    ShouldDisengage: false,
                    IsAtEndOfTrack: false,
                    SteerAngleDeg: 0.0,
                    WorkingPointCrossTrackM: 0.0,
                    TractorCrossTrackM: 0.0,
                    DisengageReason: null,
                    StatusMessage: curveWarningMessage);
            }

            double dtSec = _lastTractorDtSec;
            if (_lastMpcSolveEpochMs > 0 && _lastTractorEpochMs > _lastMpcSolveEpochMs)
            {
                dtSec = Math.Clamp((_lastTractorEpochMs - _lastMpcSolveEpochMs) * 0.001, 0.005, 0.50);
            }
            _lastMpcSolveEpochMs = _lastTractorEpochMs;

            var snap = _estimator.Current;
            var mpcResult = _mpcController.Solve(
                snap,
                preview,
                dtSec,
                trackMemory: _estimator.TrackMemory,
                terrainMap: _terrainSurface,
                mapCheckResult: _estimator.MapCheckService.LastResult);

            _lastMpcResult = mpcResult;
            _latestWorkingPointErrorM = mpcResult.CurrentWorkingPointErrorM;
            _latestTractorCrossTrackM = mpcResult.CurrentTractorCrossTrackM;

            if (!mpcResult.IsValid || mpcResult.ShouldDisengageAutoSteer)
            {
                string reason = !string.IsNullOrEmpty(mpcResult.SafetyReason)
                    ? mpcResult.SafetyReason
                    : "AutoSteer disengaged - implement steering solver fault";
                RecordSafetyDisengageLocked(reason);
                PublishLocked();
                return new PassiveImplementGuidanceOutcome(
                    HasGuidance: false,
                    HasLine: true,
                    ShouldDisengage: true,
                    IsAtEndOfTrack: false,
                    SteerAngleDeg: 0.0,
                    WorkingPointCrossTrackM: mpcResult.CurrentWorkingPointErrorM,
                    TractorCrossTrackM: mpcResult.CurrentTractorCrossTrackM,
                    DisengageReason: reason,
                    StatusMessage: curveWarningMessage);
            }

            if (mpcResult.IsAtEndOfTrack && !youTurnArmedWithPath)
            {
                string endReason = track.IsRow
                    ? Pipeline.GpsPipelineService.RowEndReason
                    : Pipeline.GpsPipelineService.PastEndOfCurveReason;
                RecordSafetyDisengageLocked(endReason);
                PublishLocked();
                return new PassiveImplementGuidanceOutcome(
                    HasGuidance: false,
                    HasLine: true,
                    ShouldDisengage: true,
                    IsAtEndOfTrack: true,
                    SteerAngleDeg: 0.0,
                    WorkingPointCrossTrackM: mpcResult.CurrentWorkingPointErrorM,
                    TractorCrossTrackM: mpcResult.CurrentTractorCrossTrackM,
                    DisengageReason: endReason,
                    StatusMessage: curveWarningMessage);
            }

            // Runaway working-point cross-track error safety bound
            double maxWpErrM = Math.Max(0.10, _configStore.Tool.MaxWorkingPointErrorM);
            if (Math.Abs(mpcResult.CurrentWorkingPointErrorM) > maxWpErrM)
            {
                RecordSafetyDisengageLocked(RunawayWorkingPointErrorReason);
                PublishLocked();
                return new PassiveImplementGuidanceOutcome(
                    HasGuidance: false,
                    HasLine: true,
                    ShouldDisengage: true,
                    IsAtEndOfTrack: false,
                    SteerAngleDeg: 0.0,
                    WorkingPointCrossTrackM: mpcResult.CurrentWorkingPointErrorM,
                    TractorCrossTrackM: mpcResult.CurrentTractorCrossTrackM,
                    DisengageReason: RunawayWorkingPointErrorReason,
                    StatusMessage: curveWarningMessage);
            }

            bool isJointed = _chainConfig.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;
            bool usingBorrowedRoll = isJointed &&
                                     snap.ActiveRollSource != ImplementRollSource.Sensor &&
                                     (snap.ActiveRollSource == ImplementRollSource.BorrowedFromTractor ||
                                      snap.OperatorWarningRequired ||
                                      !_configStore.Tool.HasDedicatedImplementRoll);
            if (usingBorrowedRoll && !_borrowedRollWarnedThisSession)
            {
                _borrowedRollWarnedThisSession = true;
                _logger.LogWarning("[PassiveImplementSteer] {Warning}", BorrowedRollWarningMessage);
                curveWarningMessage ??= BorrowedRollWarningMessage;
            }

            _lastCommandedSteerDeg = mpcResult.CommandedSteerAngleDeg;
            PublishLocked();
            return new PassiveImplementGuidanceOutcome(
                HasGuidance: true,
                HasLine: true,
                ShouldDisengage: false,
                IsAtEndOfTrack: mpcResult.IsAtEndOfTrack,
                SteerAngleDeg: mpcResult.CommandedSteerAngleDeg,
                WorkingPointCrossTrackM: mpcResult.CurrentWorkingPointErrorM,
                TractorCrossTrackM: mpcResult.CurrentTractorCrossTrackM,
                DisengageReason: null,
                StatusMessage: curveWarningMessage);
        }
    }

    public bool UpdateFreeDrivePreview(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        out double workingPointCrossTrackM)
    {
        workingPointCrossTrackM = 0.0;
        if (!_configStore.Tool.IsPassiveSteerEnabled)
        {
            return false;
        }

        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            var snap = _estimator.Current;
            if (!snap.IsValid)
            {
                return false;
            }

            var preview = GetOrBuildPassPreviewLocked(track, passNumber, nudgeOffset, out bool hasLine, out _);
            if (!hasLine || preview == null)
            {
                return false;
            }

            preview.AcquireDirectionFromHeading(snap.TractorAxleE, snap.TractorAxleN, snap.TractorHeadingRad);
            var wpProj = preview.Project(snap.WorkingPointE, snap.WorkingPointN);
            var trProj = preview.Project(snap.TractorAxleE, snap.TractorAxleN);
            _latestWorkingPointErrorM = wpProj.SignedCrossTrackM;
            _latestTractorCrossTrackM = trProj.SignedCrossTrackM;
            workingPointCrossTrackM = _latestWorkingPointErrorM;
            PublishLocked();
            return true;
        }
    }

    public PassiveImplementSteerTelemetry GetTelemetrySnapshot() => ReadPublished().Telemetry;

    private void PublishLocked()
    {
        var next = new PublishedState(
            _chainConfig,
            _estimator.Current,
            _lastMpcResult,
            BuildTelemetryLocked());
        Interlocked.Increment(ref _publishVersion);
        _published = next;
        Interlocked.Increment(ref _publishVersion);
    }

    private PublishedState ReadPublished()
    {
        var spin = new SpinWait();
        while (true)
        {
            int v1 = Volatile.Read(ref _publishVersion);
            if ((v1 & 1) == 0)
            {
                var s = _published;
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _publishVersion) == v1) return s;
            }
            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    private void FeedImplementPacketLocked(
        in ImplementGpsPacket pkt,
        LocalPlane? activePlane,
        double driftE,
        double driftN)
    {
        _latestImplFixQuality = pkt.FixQuality;

        double easting;
        double northing;
        if (pkt.HasLocalCoordinates)
        {
            easting = pkt.Easting + driftE;
            northing = pkt.Northing + driftN;
        }
        else if (activePlane != null && pkt.FixQuality > 0)
        {
            var geo = activePlane.ConvertWgs84ToGeoCoord(new Wgs84(pkt.Latitude, pkt.Longitude));
            easting = geo.Easting + driftE;
            northing = geo.Northing + driftN;
        }
        else
        {
            easting = 0.0;
            northing = 0.0;
        }

        ImplementRollSource rollSource;
        if (pkt.HasExplicitRollSource)
        {
            rollSource = pkt.ExplicitRollSource;
        }
        else
        {
            bool hasSensorRoll = pkt.RollValid &&
                                 (_estimatorOptions.HasDedicatedImplementRoll || pkt.ImuValid || pkt.HasDualHeading);
            rollSource = hasSensorRoll ? ImplementRollSource.Sensor : ImplementRollSource.None;
        }

        double rollRad = rollSource == ImplementRollSource.Sensor ? pkt.RollDeg * DegToRad : 0.0;
        double pitchRad = rollSource == ImplementRollSource.Sensor ? pkt.PitchDeg * DegToRad : 0.0;
        double verticalH = _chainConfig.ImplementAntennaHeight * Math.Cos(rollRad) * Math.Cos(pitchRad);
        double groundElevM = pkt.Altitude - verticalH;

        var implFix = new SimulatedReceiverFix(
            UtcEpochMs: pkt.UtcEpochMs,
            Easting: easting,
            Northing: northing,
            AltitudeM: pkt.Altitude,
            GroundElevationM: groundElevM,
            HeadingRad: ImplementJointGeometry.NormalizeAngle(pkt.HeadingDeg * DegToRad),
            RollRad: rollRad,
            PitchRad: pitchRad,
            SpeedMs: pkt.SpeedMps,
            IsRtkFixed: pkt.FixQuality == 4,
            RollSource: rollSource);

        double? implYawRadS = (pkt.ImuValid && Math.Abs(pkt.YawRateDegS) < 360.0)
            ? pkt.YawRateDegS * DegToRad
            : null;

        _estimator.UpdateImplementFix(implFix, implYawRadS, _terrainSurface);
    }

    private bool TryEvaluatePreSolveSafetyFaultLocked(out string reason)
    {
        var linkage = _chainConfig.LinkageType;
        bool isJointed = linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;
        bool receiverConfigured = _implementReceiverService.ActiveSourceMode != ImplementReceiverSourceMode.Disabled;

        if (_isReverseThisCycle)
        {
            reason = ReverseNotSupportedReason;
            return true;
        }

        // 1. Jointed implements require an active implement receiver
        if (isJointed && !receiverConfigured)
        {
            reason = MissingImplementReceiverReason;
            return true;
        }

        var snap = _estimator.Current;

        // 2. Tractor RTK Fixed is mandatory for passive implement steering
        if (!_tractorRtkValidThisCycle || snap.HealthStatus == EstimatorHealthStatus.TractorFixOrRtkLost)
        {
            reason = MissingTractorRtkReason;
            return true;
        }

        // 3. Tractor roll correction (and dedicated implement roll when configured) must be valid
        if (!_tractorRollValidThisCycle)
        {
            reason = LostTractorRollReason;
            return true;
        }

        if (snap.HealthStatus == EstimatorHealthStatus.RollSensorFault)
        {
            reason = snap.SafetyReason.StartsWith("Tractor", StringComparison.OrdinalIgnoreCase)
                ? LostTractorRollReason
                : LostDedicatedImplementRollReason;
            return true;
        }

        // 4. Jointed implement fix presence & 0.30 s dropout limit
        if (isJointed && snap.HealthStatus == EstimatorHealthStatus.Uninitialized)
        {
            reason = WaitingForImplementFixReason;
            return true;
        }

        if (snap.HealthStatus == EstimatorHealthStatus.ImplementFixLost)
        {
            reason = LostImplementFixReason;
            return true;
        }

        // 5. Estimator geometry / tongue-length residual bound
        if (snap.HealthStatus == EstimatorHealthStatus.RunawayEstimationError ||
            (isJointed && Math.Abs(snap.TongueLengthResidualM) > _estimatorOptions.MaxPlausibleTongueErrorM))
        {
            reason = TongueGeometryMismatchReason;
            return true;
        }

        if (!snap.IsValid || snap.ShouldDisengageAutoSteer)
        {
            reason = !string.IsNullOrEmpty(snap.SafetyReason)
                ? snap.SafetyReason
                : "AutoSteer disengaged - implement state estimator unhealthy";
            return true;
        }

        // 6. Hitch articulation (jackknife) guard
        if (isJointed)
        {
            double maxArtDeg = _configStore.Tool.MaxArticulationAngleDeg;
            if (Math.Abs(snap.HitchJointAngleDeg) > maxArtDeg ||
                (linkage == ImplementLinkageType.TowBetweenTractor &&
                 Math.Abs(snap.SecondHitchJointAngleDeg) > maxArtDeg))
            {
                reason = ExcessiveArticulationReason;
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    private void RecordSafetyDisengageLocked(string reason)
    {
        _lastDisengageReason = reason;
        _lastCommandedSteerDeg = 0.0;
        _lastMpcSolveEpochMs = 0;
        _mpcController.Reset();
        _autoSteerService.Disengage();
    }

    private GuidanceLinePreview? GetOrBuildPassPreviewLocked(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        out bool hasLine,
        out string? statusMessage)
    {
        statusMessage = null;
        double widthMinusOverlap = Math.Max(0.1, _configStore.ActualToolWidth - _configStore.Tool.Overlap);
        // WorkingPointE/N already includes Tool.Offset via KinematicChainConfig.ImplementOffset,
        // so the target path is the tool's pass centerline (toolShift = 0.0).
        double distAway = Models.Track.PassGeometry.Offset(track, passNumber, widthMinusOverlap, nudgeOffset, toolShift: 0.0);
        bool extendCurve = track.Points.Count > 2 && !track.IsClosed && !track.IsRow;
        double uTurnRadius = _configStore.Guidance.UTurnRadius;

        if (ReferenceEquals(_cachedSourceTrack, track) &&
            ReferenceEquals(_cachedSourcePoints, track.Points) &&
            _cachedSourcePointsCount == track.Points.Count &&
            _cachedDistAway == distAway &&
            _cachedExtendCurve == extendCurve &&
            _cachedUTurnRadius == uTurnRadius &&
            _cachedIsClosed == track.IsClosed)
        {
            hasLine = _cachedHasLine;
            return _cachedLinePreview;
        }

        List<Vec3> targetPoints;
        if (Math.Abs(distAway) < 0.01)
        {
            targetPoints = extendCurve
                ? CurveProcessing.ExtendCurveEnds(track.Points)
                : track.Points;
        }
        else if (track.Points.Count == 2)
        {
            var a = track.Points[0];
            var b = track.Points[1];
            double right = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) + Math.PI / 2.0;
            double de = Math.Sin(right) * distAway;
            double dn = Math.Cos(right) * distAway;
            targetPoints = new List<Vec3>(2)
            {
                new(a.Easting + de, a.Northing + dn, a.Heading),
                new(b.Easting + de, b.Northing + dn, b.Heading)
            };
        }
        else
        {
            var cachedPass = _offsetPasses.Get(track, distAway, uTurnRadius);
            if (cachedPass.PercentRemoved > 10.0 && passNumber != _lastWarnedPassNumber)
            {
                if ((DateTime.UtcNow - _lastCurveLimitWarning).TotalSeconds > 10.0)
                {
                    _lastCurveLimitWarning = DateTime.UtcNow;
                    _lastWarnedPassNumber = passNumber;
                    double minRadius = CurveProcessing.CalculateMinRadiusOfCurvature(track.Points);
                    int maxPasses = CurveProcessing.CalculateMaxInwardPasses(track.Points, widthMinusOverlap);
                    statusMessage = $"Curve too tight! {cachedPass.PercentRemoved:F0}% removed. Max ~{maxPasses} inward passes (min radius: {minRadius:F1}m)";
                }
            }

            targetPoints = extendCurve ? CurveProcessing.ExtendPass(cachedPass) : new List<Vec3>(cachedPass.Points);
        }

        _cachedSourceTrack = track;
        _cachedSourcePoints = track.Points;
        _cachedSourcePointsCount = track.Points.Count;
        _cachedDistAway = distAway;
        _cachedExtendCurve = extendCurve;
        _cachedUTurnRadius = uTurnRadius;
        _cachedIsClosed = track.IsClosed;

        if (targetPoints.Count < 2)
        {
            _cachedHasLine = false;
            _cachedLinePreview = null;
            hasLine = false;
            return null;
        }

        var syntheticTrack = new TrackModel
        {
            Name = track.Name,
            Points = targetPoints,
            Type = track.Type,
            IsClosed = track.IsClosed
        };
        _cachedLinePreview = GuidanceLinePreview.FromTrack(syntheticTrack);
        _cachedHasLine = true;
        hasLine = true;
        return _cachedLinePreview;
    }

    private long ResolveTractorEpochMsLocked(GpsData data)
    {
        long epochMs;
        if (data.UtcEpochMs > 0)
        {
            epochMs = data.UtcEpochMs;
        }
        else
        {
            long elapsedMs = (long)Math.Round(Stopwatch.GetElapsedTime(_anchorStopwatchTicks).TotalMilliseconds);
            epochMs = _anchorUtcEpochMs + elapsedMs;
        }

        // Guard strict monotonicity when wall-clock resolution rounds two back-to-back calls to the same ms
        if (_lastTractorEpochMs > 0)
        {
            if (epochMs <= _lastTractorEpochMs)
            {
                epochMs = _lastTractorEpochMs + 1;
            }
            _lastTractorDtSec = Math.Clamp((epochMs - _lastTractorEpochMs) * 0.001, 0.005, 0.50);
        }
        else
        {
            int cfgHz = Math.Clamp(_configStore.Connections.GpsUpdateRate, 1, 100);
            _lastTractorDtSec = 1.0 / cfgHz;
        }
        _lastTractorEpochMs = epochMs;
        return epochMs;
    }

    private void EnsureRigConfiguredLocked()
    {
        bool profilePairChanged =
            !string.Equals(_activeVehicleProfile, _configStore.ActiveVehicleProfileName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_activeToolProfile, _configStore.ActiveToolProfileName, StringComparison.OrdinalIgnoreCase);

        if (!_rigConfigDirty && !profilePairChanged)
        {
            return;
        }
        _rigConfigDirty = false;

        var desiredConfig = BuildChainConfig(_configStore);
        var desiredOptions = BuildEstimatorOptions(_configStore, desiredConfig.LinkageType, _implementReceiverService.ActiveSourceMode);

        bool configChanged = desiredConfig != _chainConfig ||
                             desiredOptions.HasDedicatedImplementRoll != _estimatorOptions.HasDedicatedImplementRoll ||
                             desiredOptions.ImplementHasDualHeading != _estimatorOptions.ImplementHasDualHeading ||
                             desiredOptions.ExpectImplementReceiver != _estimatorOptions.ExpectImplementReceiver;

        if (!configChanged && !profilePairChanged)
        {
            return;
        }

        _chainConfig = desiredConfig;
        _estimatorOptions = desiredOptions;
        _estimator = new ImplementStateEstimator(_chainConfig, _estimatorOptions);
        _learner = new RigSlipLearner(_chainConfig);
        _mpcController = new ImplementLineMpcController(_chainConfig);
        _cachedLinePreview = null;
        _cachedSourceTrack = null;
        _lastMpcSolveEpochMs = 0;
        _lastCommandedSteerDeg = 0.0;
        _borrowedRollWarnedThisSession = false;

        LoadActivePairingLocked();
        PublishLocked();
    }

    private void LoadActivePairingLocked()
    {
        _activeVehicleProfile = _configStore.ActiveVehicleProfileName ?? string.Empty;
        _activeToolProfile = _configStore.ActiveToolProfileName ?? string.Empty;
        _activePairingDisplay = BuildPairingDisplayName(_activeVehicleProfile, _activeToolProfile);

        var profile = _configStore.ActiveImplementPairingProfile;
        if (profile == null ||
            profile.LinkageType != _chainConfig.LinkageType ||
            !string.Equals(profile.VehicleProfileName, ImplementPairingKey.NormalizeName(_activeVehicleProfile), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(profile.ToolProfileName, ImplementPairingKey.NormalizeName(_activeToolProfile), StringComparison.OrdinalIgnoreCase))
        {
            profile = _configService.PairingProfiles.LoadOrCreate(
                _activeVehicleProfile,
                _activeToolProfile,
                _chainConfig.LinkageType);
            _configStore.ActiveImplementPairingProfile = profile;
        }

        _learner.LoadFromProfile(profile, _estimator, _mpcController);
        _lastObservedAcceptedWindows = _learner.AcceptedWindows;
        _lastPersistedAcceptedWindows = _learner.AcceptedWindows;
        _pairingDirty = false;
    }

    private static string BuildPairingDisplayName(string vehicle, string tool)
    {
        string v = string.IsNullOrWhiteSpace(vehicle) ? "Default" : vehicle.Trim();
        string t = string.IsNullOrWhiteSpace(tool) ? "Default" : tool.Trim();
        return $"{v} + {t}";
    }

    private static KinematicChainConfig BuildChainConfig(ConfigurationStore store)
    {
        var v = store.Vehicle;
        var t = store.Tool;
        var linkage = ImplementLinkageTypeResolver.FromToolConfig(t);

        double tractorHitch = linkage switch
        {
            ImplementLinkageType.RearMounted => Math.Max(0.0, v.ThreePointHitchLength + t.WorkingPointFromHitch),
            ImplementLinkageType.FrontMounted => Math.Max(0.0, v.ThreePointHitchLength),
            _ => Math.Max(0.0, double.IsFinite(v.HitchLength) ? v.HitchLength : 1.5)
        };

        double frontHitch = linkage == ImplementLinkageType.FrontMounted
            ? Math.Max(0.0, v.FrontHitchLength + t.WorkingPointFromHitch)
            : Math.Max(0.0, v.FrontHitchLength);

        return new KinematicChainConfig
        {
            LinkageType = linkage,
            Wheelbase = Math.Max(0.5, v.Wheelbase),
            TractorHitchLength = tractorHitch,
            FrontHitchLength = frontHitch,
            TractorAntennaPivot = v.AntennaPivot,
            TractorAntennaOffset = v.AntennaOffset,
            TractorAntennaHeight = Math.Max(0.0, v.AntennaHeight),
            MaxSteerAngleDeg = Math.Clamp(v.MaxSteerAngle, 5.0, 75.0),
            ImplementHitchLength = Math.Max(0.1, Math.Abs(t.TrailingHitchLength)),
            ToolToPivot = t.TrailingToolToPivotLength,
            ImplementOffset = t.Offset,
            WorkingWidth = Math.Max(0.5, store.ActualToolWidth),
            ImplementAntennaBehindAxle = t.ImplementAntennaBehindAxle,
            ImplementAntennaOffset = t.ImplementAntennaOffset,
            ImplementAntennaHeight = Math.Max(0.0, t.ImplementAntennaHeight),
            TankHitchLength = Math.Max(0.1, Math.Abs(t.TankTrailingHitchLength)),
            TankRearHitch = Math.Max(0.0, t.TankRearHitchLength)
        };
    }

    private static ImplementEstimatorOptions BuildEstimatorOptions(
        ConfigurationStore store,
        ImplementLinkageType linkage,
        ImplementReceiverSourceMode receiverSource)
    {
        var t = store.Tool;
        bool isJointed = linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;

        // Jointed tools ALWAYS require the implement receiver; mounted tools treat it as optional.
        bool? expectImplRx = isJointed
            ? true
            : (receiverSource == ImplementReceiverSourceMode.Disabled ? false : null);

        return new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = t.HasDedicatedImplementRoll,
            ImplementHasDualHeading = t.ImplementHasDualHeading,
            ExpectImplementReceiver = expectImplRx,
            MaxImplementFixDropoutSec = 0.30,
            MaxTractorFixDropoutSec = 0.30
        };
    }

    private PassiveImplementSteerTelemetry BuildTelemetryLocked()
    {
        bool enabled = _configStore.Tool.IsPassiveSteerEnabled;
        var snap = _estimator.Current;
        var learn = _learner.Current;
        var linkage = _chainConfig.LinkageType;
        bool isJointed = linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;

        var rxMode = _implementReceiverService.ActiveSourceMode;
        int rxPort = _implementReceiverService.ActivePort;
        bool rxConnected = _implementReceiverService.IsConnected;
        double rxRateHz = rxConnected ? _implementReceiverService.Sentences.GetRateHz() : 0.0;
        int implFixQuality = rxConnected ? _latestImplFixQuality : 0;

        bool borrowedRollWarning = enabled &&
                                   isJointed &&
                                   (snap.ActiveRollSource == ImplementRollSource.BorrowedFromTractor ||
                                    snap.OperatorWarningRequired ||
                                    !_configStore.Tool.HasDedicatedImplementRoll);
        if (snap.ActiveRollSource == ImplementRollSource.Sensor && !snap.OperatorWarningRequired)
        {
            borrowedRollWarning = false;
        }

        double fixAgeSec = double.IsFinite(snap.ImplementFixAgeSec) ? snap.ImplementFixAgeSec : -1.0;

        return new PassiveImplementSteerTelemetry(
            IsEnabled: enabled,
            LinkageType: linkage,
            ReceiverSourceMode: rxMode,
            ReceiverPort: rxPort,
            ReceiverConnected: rxConnected,
            ImplementFixQuality: implFixQuality,
            ImplementFixRateHz: rxRateHz,
            ImplementFixAgeSec: fixAgeSec,
            HealthStatus: snap.HealthStatus,
            EstimatorValid: snap.IsValid,
            ActiveRollSource: snap.ActiveRollSource,
            BorrowedRollWarningActive: borrowedRollWarning,
            MapHealthStatus: _estimator.MapCheckService.CurrentStatus,
            TerrainCoveredCells: _fieldTerrainGrid?.CoveredCellCount ?? 0,
            TerrainHealedStamps: _fieldTerrainGrid?.HealedStampCount ?? 0,
            WorkingPointErrorM: _latestWorkingPointErrorM,
            TractorCrossTrackM: _latestTractorCrossTrackM,
            CommandedSteerAngleDeg: _lastCommandedSteerDeg,
            HitchJointAngleDeg: snap.HitchJointAngleDeg,
            SecondHitchJointAngleDeg: snap.SecondHitchJointAngleDeg,
            CrabAngleDeg: snap.CrabAngleDeg,
            TractorSlipDeg: snap.TractorRearSlipDeg,
            ImplementSlipDeg: snap.ImplementSlipDeg,
            SteeringEfficiencyEta: snap.SteeringEfficiencyEta,
            TongueResidualM: snap.TongueLengthResidualM,
            TrustGateStatus: learn.LastGateStatus,
            LearnedWindows: learn.AcceptedWindows,
            LearnedDistanceM: learn.TotalLearnedDistanceM,
            ImplementLearnedTrust: learn.ImplementModel.TrustWeight,
            TractorLearnedTrust: learn.TractorRearModel.TrustWeight,
            LearnedSteeringEta: learn.LearnedSteeringEta,
            ActivePairingKey: _activePairingDisplay,
            LastDisengageReason: _lastDisengageReason);
    }

    private void OnStoreProfileLoadedOrSaved(object? sender, EventArgs e)
    {
        _rigConfigDirty = true;
        FlushDirtyPairingOnly();
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            LoadActivePairingLocked();
            PublishLocked();
        }
    }

    private void OnRigGeometryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _rigConfigDirty = true;
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            PublishLocked();
        }
    }

    private void OnConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionConfig.ImplementReceiverSource)
            or nameof(ConnectionConfig.ImplementReceiverPort)
            or nameof(ConnectionConfig.ImplementGpsUpdateRate))
        {
            _rigConfigDirty = true;
            lock (_syncLock)
            {
                EnsureRigConfiguredLocked();
                PublishLocked();
            }
        }
    }

    private void OnActiveFieldChanged(object? sender, Field? newField)
    {
        // Flush any dirty pairing & healed terrain map from the previous field before switching
        FlushPersistence();

        lock (_syncLock)
        {
            ApplyFieldChangeLocked(newField);
            PublishLocked();
        }
    }

    private void ApplyFieldChangeLocked(Field? field)
    {
        _estimator.Reset(clearLearnedModel: false);
        _learner.ResetWindow();
        _mpcController.Reset();
        _implementReceiverService.Reset();
        _lastConsumedImplSequence = 0;
        _latestImplFixQuality = 0;
        _lastCommandedSteerDeg = 0.0;
        _lastMpcSolveEpochMs = 0;
        _lastTractorEpochMs = 0;
        _latestWorkingPointErrorM = 0.0;
        _latestTractorCrossTrackM = 0.0;
        _borrowedRollWarnedThisSession = false;
        _lastDisengageReason = string.Empty;

        if (field == null || string.IsNullOrWhiteSpace(field.DirectoryPath))
        {
            _activeFieldDirectory = null;
            _activeFieldOriginLat = 0.0;
            _activeFieldOriginLon = 0.0;
            _fieldTerrainGrid = null;
            _terrainSurface = null;
            _lastSavedHealedStampCount = 0;
            return;
        }

        _activeFieldDirectory = field.DirectoryPath;
        _activeFieldOriginLat = field.Origin.Latitude;
        _activeFieldOriginLon = field.Origin.Longitude;

        try
        {
            var grid = FieldTerrainGrid.LoadFromFieldDirectory(
                field.DirectoryPath,
                new FieldTerrainGridOptions { ExtraBoundsMarginM = 30.0 });

            if (grid.CoveredCellCount > 0)
            {
                _fieldTerrainGrid = grid;
                _terrainSurface = grid;
                _lastSavedHealedStampCount = grid.HealedStampCount;
                _logger.LogInformation(
                    "[PassiveImplementSteer] Loaded terrain grid for field '{Name}' ({Cells} covered cells)",
                    field.Name,
                    grid.CoveredCellCount);
            }
            else
            {
                _fieldTerrainGrid = null;
                _terrainSurface = null;
                _lastSavedHealedStampCount = 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PassiveImplementSteer] Failed to load field terrain grid: {Message}", ex.Message);
            _fieldTerrainGrid = null;
            _terrainSurface = null;
            _lastSavedHealedStampCount = 0;
        }
    }

    private void OnPeriodicSaveTimerTick(object? state)
    {
        FlushDirtyPairingOnly();
    }

    private void FlushDirtyPairingOnly()
    {
        ImplementPairingProfile? profileToSave = null;
        lock (_syncLock)
        {
            if (_pairingDirty && _learner.AcceptedWindows > 0)
            {
                profileToSave = _learner.SaveToProfile(
                    _configStore.ActiveVehicleProfileName,
                    _configStore.ActiveToolProfileName,
                    _configStore.ActiveImplementPairingProfile);
                _configStore.ActiveImplementPairingProfile = profileToSave;
                _lastPersistedAcceptedWindows = _learner.AcceptedWindows;
                _pairingDirty = false;
                PublishLocked();
            }
        }

        if (profileToSave != null)
        {
            try
            {
                _configService.PairingProfiles.Save(profileToSave);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[PassiveImplementSteer] Periodic pairing save failed: {Message}", ex.Message);
            }
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _configStore.ProfileLoaded -= OnStoreProfileLoadedOrSaved;
        _configStore.ProfileSaved -= OnStoreProfileLoadedOrSaved;
        _configStore.Vehicle.PropertyChanged -= OnRigGeometryPropertyChanged;
        _configStore.Tool.PropertyChanged -= OnRigGeometryPropertyChanged;
        _configStore.Connections.PropertyChanged -= OnConnectionPropertyChanged;
        _fieldService.ActiveFieldChanged -= OnActiveFieldChanged;

        Stop();
    }
}
