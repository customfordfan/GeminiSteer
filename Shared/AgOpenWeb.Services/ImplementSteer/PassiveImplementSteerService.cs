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
using AgOpenWeb.Services.PathPlanning;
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
/// GPS pipeline worker thread under <c>_syncLock</c> with zero per-fix heap allocations. Candidate
/// sparse GP residual fitting executes off the hot path on <see cref="SparseGpBackgroundWorker"/>'s
/// background thread via lock-free SPSC rings and immutable snapshot reads. Lifecycle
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
    public const string SolverFaultReason =
        "AutoSteer disengaged - implement steering solver fault";
    public const string EstimatorUnhealthyReason =
        "AutoSteer disengaged - implement state estimator unhealthy";
    public const string BorrowedRollWarningMessage =
        "Warning: no dedicated implement roll sensor — borrowing tractor-track roll (reduced side-hill accuracy)";

    private const int DiagnosticRingCapacity = 32;
    private const int SolveTimeHistBins = 101;
    private const double SolveTimeHistBinWidthMs = 0.05;
    private const int ResidualHistBins = 201;
    private const double ResidualHistBinWidthM = 0.005;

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
    private long _tractorNmeaDayBaseEpochMs;
    private int _lastTractorNmeaTimeOfDayMs = -1;
    private bool _hasTractorNmeaDayBase;
    private bool _hasMotionTimeAnchor;
    private long _anchorMotionTicks;
    private long _anchorMotionEpochMs;

    private KinematicChainConfig _chainConfig;
    private ImplementEstimatorOptions _estimatorOptions;
    private ImplementStateEstimator _estimator;
    private RigSlipLearner _learner;
    private RigSlipLearnerOptions? _learnerOptionsOverride;
    private RigSlipLearner? _gpWorkerLearner;
    private readonly SparseGpBackgroundWorker _gpBackgroundWorker;
    private ImplementLineMpcController _mpcController;

    private string _activeVehicleProfile = string.Empty;
    private string _activeToolProfile = string.Empty;
    private string _activePairingDisplay = string.Empty;
    private ImplementPairingProfile? _activeLoadedPairingProfile;
    private ImplementPairingProfile? _pendingEvictedPairing;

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
    private bool _wasInYouTurnLastCycle;
    private bool _pendingFreshAcquisition = true;
    private TrackModel? _lastSolvedTrack;
    private int _lastSolvedPassNumber = int.MinValue;
    private double _lastSolvedNudgeOffset = double.NaN;
    private bool _lastSolvedHeadingSameWay = true;
    private double _configuredMaxArticulationDeg;
    private PassAcquisitionPhase _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
    private double _latestLeadInRefOffsetM;
    private double _acquisitionPeakCaptureM;
    private double _acquisitionSteepSwingMarginM;
    private double _prevAcquiringWpErrM;
    private bool _hasPrevAcquiringWpErr;
    private bool _hasFedTractorFix;

    // Built-in simulator implement synthesis (when SentenceType == Simulator and no external impl fix arrives)
    private bool _simImplActiveThisCycle;
    private bool _simImplInitialized;
    private double _simTankHeadingRad;
    private double _simImplHeadingRad;
    private double _simLastHitchE;
    private double _simLastHitchN;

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

    private PassiveSteerGuidanceMode _lastGuidanceMode;

    // Zero-allocation GuidanceLinePreview cache for active U-turn / S-turn tracking
    private IReadOnlyList<Vec3>? _cachedTurnPathRef;
    private int _cachedTurnPathCount;
    private double _cachedTurnPathFirstE;
    private double _cachedTurnPathFirstN;
    private double _cachedTurnPathLastE;
    private double _cachedTurnPathLastN;
    private GuidanceLinePreview? _cachedTurnPreview;
    private bool _turnTrackingInitialized;

    // Zero-allocation RecordedRoutePreviewAdapter cache for active recorded path playback
    private RecordedRouteGuide? _cachedRecordedGuideRef;
    private RecordedRoutePreviewAdapter? _cachedRecordedAdapter;
    private RecordedRouteGuide? _lastSolvedRecordedGuide;
    private int _recordedProgressSegHint;

    // Zero-allocation GuidanceLinePreview cache for active contour guidance
    private GuidanceLinePreview? _cachedContourPreview;
    private int _cachedContourLineVersion = int.MinValue;
    private int _cachedContourStripNum = -1;
    private int _cachedContourPointCount;
    private double _cachedContourFirstE;
    private double _cachedContourFirstN;
    private double _cachedContourMidE;
    private double _cachedContourMidN;
    private double _cachedContourLastE;
    private double _cachedContourLastN;
    private int _lastSolvedContourStripNum = -1;
    private bool _wasContourModeLastSolve;

    // Curve-tightness warning throttle
    private DateTime _lastCurveLimitWarning = DateTime.MinValue;
    private int _lastWarnedPassNumber = int.MinValue;

    // Pairing persistence tracking
    private int _lastObservedAcceptedWindows;
    private int _lastPersistedAcceptedWindows;
    private int _lastPersistedGpFitCount;
    private bool _pairingDirty;
    private bool _borrowedRollWarnedThisSession;
    private bool _engagedWithDedicatedImplementRoll;
    private volatile bool _rigConfigDirty = true;
    private string _lastDisengageReason = string.Empty;

    // Zero-allocation diagnostic rings & histograms (read/copied only off hot path in GetDiagnosticsSnapshot)
    private readonly PassiveSteerRollTransition[] _rollTransitionRing = new PassiveSteerRollTransition[DiagnosticRingCapacity];
    private int _rollTransitionHead;
    private int _rollTransitionCountInRing;
    private long _rollTransitionTotalCount;
    private ImplementRollSource _lastObservedRollSource = ImplementRollSource.None;

    private readonly PassiveSteerDisengageEvent[] _disengageRing = new PassiveSteerDisengageEvent[DiagnosticRingCapacity];
    private int _disengageHead;
    private int _disengageCountInRing;
    private long _totalDisengageCount;

    private long _updateCycleCount;
    private long _cyclesRollSensor;
    private long _cyclesRollBorrowed;
    private long _cyclesRollNone;

    private readonly int[] _solveTimeHist = new int[SolveTimeHistBins];
    private long _totalSolveCount;
    private long _lineSolveCount;
    private long _turnSolveCount;
    private long _contourSolveCount;
    private long _recordedSolveCount;
    private long _solveOver2MsCount;
    private double _solveTimeSumMs;
    private double _solveTimeMaxMs;
    private double _lastSolveTimeMs;
    private int _lastSqpIterations;
    private int _maxSqpIterations;

    private readonly int[] _allWpResHist = new int[ResidualHistBins];
    private long _allWpResCount;
    private double _allWpResSumAbsM;
    private double _allWpResSumSqM2;
    private double _allWpResMaxAbsM;

    private readonly int[] _onPassWpResHist = new int[ResidualHistBins];
    private long _onPassWpResCount;
    private double _onPassWpResSumAbsM;
    private double _onPassWpResSumSqM2;
    private double _onPassWpResMaxAbsM;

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
        Volatile.Write(ref _gpWorkerLearner, _learner);
        _gpBackgroundWorker = new SparseGpBackgroundWorker(
            workAction: () => Volatile.Read(ref _gpWorkerLearner)?.ProcessPendingGpTraining(),
            onError: ex =>
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "[PassiveImplementSteer] Background sparse GP training failed");
                }
            },
            threadName: "PassiveSteerSparseGp");
        _configuredMaxArticulationDeg = ResolveEffectiveMaxArticulationDeg(_configStore.Tool);
        _mpcController = new ImplementLineMpcController(_chainConfig, BuildMpcOptions(_configStore));

        LoadActivePairingLocked();
        if (_fieldService.ActiveField is { } initialField)
        {
            ApplyFieldChangeLocked(initialField);
        }

        _configStore.ProfileLoaded += OnStoreProfileLoadedOrSaved;
        _configStore.ProfileSaved += OnStoreProfileLoadedOrSaved;
        _configStore.Vehicle.PropertyChanged += OnRigGeometryPropertyChanged;
        _configStore.Tool.PropertyChanged += OnRigGeometryPropertyChanged;
        _configStore.AutoSteer.PropertyChanged += OnRigControlPropertyChanged;
        _configStore.Simulator.PropertyChanged += OnRigControlPropertyChanged;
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
        _gpBackgroundWorker.Start();
        _periodicSaveTimer = new Timer(OnPeriodicSaveTimerTick, null, PeriodicSaveIntervalMs, PeriodicSaveIntervalMs);
    }

    public void Stop()
    {
        if (!_isStarted) return;
        _isStarted = false;
        _periodicSaveTimer?.Dispose();
        _periodicSaveTimer = null;
        _gpBackgroundWorker.Stop();
        FlushPersistence();
        _implementReceiverService.Stop();
    }

    internal RigSlipLearner SlipLearnerForTesting => _learner;
    internal bool WaitForBackgroundGpIdle(int timeoutMs = 2000) => _gpBackgroundWorker.WaitForIdle(timeoutMs);
    internal int BackgroundGpWorkerThreadId => _gpBackgroundWorker.WorkerThreadId;

    internal void ConfigureLearnerOptionsForTesting(RigSlipLearnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_syncLock)
        {
            _learnerOptionsOverride = options;
            _learner = new RigSlipLearner(_chainConfig, _learnerOptionsOverride);
            Volatile.Write(ref _gpWorkerLearner, _learner);
            LoadActivePairingLocked();
            PublishLocked();
        }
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
            _mpcController.ResetLearnedModel();
            _mpcController.SetActiveSlipCoefficients(
                _estimator.ActiveTractorSlip,
                _estimator.ActiveImplementSlip,
                _estimator.ActiveTankSlip);

            freshProfile = ImplementPairingProfile.CreateDefault(
                vehicleName,
                toolName,
                _chainConfig.LinkageType);
            _configStore.ActiveImplementPairingProfile = freshProfile;
            _activeLoadedPairingProfile = freshProfile;
            _lastObservedAcceptedWindows = 0;
            _lastPersistedAcceptedWindows = 0;
            _lastPersistedGpFitCount = 0;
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

            int currentGpFits = _learner.TractorRearGpCandidate.FitCount + _learner.ImplementGpCandidate.FitCount;
            if ((_pairingDirty || currentGpFits != _lastPersistedGpFitCount) && _learner.AcceptedWindows > 0)
            {
                profileToSave = _learner.SaveToProfile(
                    _activeVehicleProfile,
                    _activeToolProfile,
                    _activeLoadedPairingProfile);
                _activeLoadedPairingProfile = profileToSave;
                if (string.Equals(_activeVehicleProfile, _configStore.ActiveVehicleProfileName ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(_activeToolProfile, _configStore.ActiveToolProfileName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    _configStore.ActiveImplementPairingProfile = profileToSave;
                }
                _lastPersistedAcceptedWindows = _learner.AcceptedWindows;
                _lastPersistedGpFitCount = currentGpFits;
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

        FlushEvictedPairingIfAny();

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

    private bool IsPassiveSteerActive =>
        _configStore.Connections.ImplementSteerEnabled || _configStore.Tool.IsPassiveSteerEnabled;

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
        bool autoSteerEngaged,
        bool isInYouTurn = false)
    {
        if (!IsPassiveSteerActive)
        {
            return;
        }

        if (_implementReceiverService is Implement.ClaudesteerImplementReceiverBridge bridge)
        {
            bridge.IngestFromLink();
        }

        bool shouldFlushAfterDisengage = false;
        bool hasEvictedPairing = false;

        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            hasEvictedPairing = _pendingEvictedPairing != null;

            if (_wasAutoSteerEngagedLastCycle && !autoSteerEngaged)
            {
                _mpcController.Reset();
                _cachedLinePreview?.UnlockTravelDirection();
                _lastCommandedSteerDeg = 0.0;
                _lastMpcSolveEpochMs = 0;
                _borrowedRollWarnedThisSession = false;
                _engagedWithDedicatedImplementRoll = false;
                _pendingFreshAcquisition = true;
                _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
                _latestLeadInRefOffsetM = 0.0;
                ResetAcquisitionSafetyBoundsLocked();
                _cachedTurnPathRef = null;
                _cachedTurnPreview = null;
                _turnTrackingInitialized = false;
                _cachedContourPreview?.UnlockTravelDirection();
                _wasContourModeLastSolve = false;
                _lastSolvedContourStripNum = -1;
                _lastSolvedRecordedGuide = null;
                _lastGuidanceMode = PassiveSteerGuidanceMode.None;
                shouldFlushAfterDisengage = _pairingDirty;
            }
            if (autoSteerEngaged && !_wasAutoSteerEngagedLastCycle)
            {
                _lastDisengageReason = string.Empty;
                _pendingFreshAcquisition = true;
                _cachedLinePreview?.UnlockTravelDirection();
            }
            _wasAutoSteerEngagedLastCycle = autoSteerEngaged;

            if (isInYouTurn)
            {
                if (!_wasInYouTurnLastCycle && _lastGuidanceMode != PassiveSteerGuidanceMode.UTurn)
                {
                    _mpcController.Reset();
                    _lastMpcSolveEpochMs = 0;
                    _turnTrackingInitialized = false;
                }
                _pendingFreshAcquisition = true;
                _cachedLinePreview?.UnlockTravelDirection();
                _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
                _latestLeadInRefOffsetM = 0.0;
            }
            _wasInYouTurnLastCycle = isInYouTurn;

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

            bool isSimulator = tractorData.SentenceType == GpsSentenceType.Simulator;
            if (isSimulator && wasAngleDeg == null && double.IsFinite(tractorData.SimulatorWheelDeg))
            {
                wasAngleDeg = tractorData.SimulatorWheelDeg;
            }
            _simImplActiveThisCycle = false;

            bool rxEnabled = _implementReceiverService.ActiveSourceMode != ImplementReceiverSourceMode.Disabled;
            Span<ImplementGpsPacket> implPackets = stackalloc ImplementGpsPacket[16];
            int implCount = rxEnabled
                ? _implementReceiverService.DrainNewPackets(ref _lastConsumedImplSequence, implPackets)
                : 0;

            // On cold start (before the first tractor fix anchors the estimator), feed tractor first
            // so synchronous/pre-queued implement fixes are not dropped by UpdateImplementFix.
            int idx = 0;
            if (_hasFedTractorFix)
            {
                // Feed strictly earlier implement fixes before the tractor fix so same-timestamp (==)
                // fixes run tractor-first then implement, matching ImplementStateEstimator.Update.
                while (idx < implCount && NormalizeImplementEpochMsLocked(in implPackets[idx], tractorEpochMs) < tractorEpochMs)
                {
                    FeedImplementPacketLocked(in implPackets[idx], activePlane, driftE, driftN, tractorEpochMs);
                    idx++;
                }
            }

            _estimator.UpdateTractorFix(
                tractorFix,
                commandedSteerAngleDeg: _lastCommandedSteerDeg,
                wheelAngleSensorDeg: wasAngleDeg,
                tractorImuYawRateRadS: tractorYawRadS,
                terrainMap: _terrainSurface);
            _hasFedTractorFix = true;

            // Feed any implement fixes waiting from cold start or stamped ahead of tractorEpochMs
            while (idx < implCount)
            {
                FeedImplementPacketLocked(in implPackets[idx], activePlane, driftE, driftN, tractorEpochMs);
                idx++;
            }

            // In built-in simulator mode, synthesize a kinematic RTK-fixed implement fix when no
            // external implement receiver packet arrived, so passive implement steering can be tested
            // without a second physical receiver or UDP stream.
            if (isSimulator &&
                implCount == 0 &&
                (!rxEnabled || !_implementReceiverService.IsConnected) &&
                _tractorRtkValidThisCycle &&
                _chainConfig.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
            {
                FeedSimulatedImplementFixLocked(
                    tractorEpochMs,
                    antennaE,
                    antennaN,
                    tractorHeadingRad,
                    tractorRollRad,
                    tractorGroundElev,
                    fusedTractorPos.Speed);
                _simImplActiveThisCycle = true;
                _latestImplFixQuality = 4;
            }

            var snap = _estimator.Current;
            if (!autoSteerEngaged)
            {
                _engagedWithDedicatedImplementRoll = false;
            }
            else if (snap.ActiveRollSource == ImplementRollSource.Sensor)
            {
                _engagedWithDedicatedImplementRoll = true;
            }
            RecordRollCycleAndTransitionLocked(in snap);
            if (!isReverse && !isInYouTurn)
            {
                _learner.Observe(in snap, _estimator, _mpcController);
                if (_learner.AcceptedWindows != _lastObservedAcceptedWindows)
                {
                    _lastObservedAcceptedWindows = _learner.AcceptedWindows;
                    _pairingDirty = true;
                    _gpBackgroundWorker.NotifyWorkAvailable();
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
        if (hasEvictedPairing)
        {
            FlushEvictedPairingIfAny();
        }
    }

    public bool TryCheckEngagedSafetyFault(out string disengageReason)
    {
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            if (TryEvaluatePreSolveSafetyFaultLocked(out disengageReason))
            {
                RecordSafetyDisengageLocked(disengageReason, _lastGuidanceMode);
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
                RecordSafetyDisengageLocked(safetyFault, PassiveSteerGuidanceMode.TrackLine);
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

            bool solveGap = _lastMpcSolveEpochMs > 0 && (_lastTractorEpochMs - _lastMpcSolveEpochMs) > 600;
            bool targetChanged = !ReferenceEquals(_lastSolvedTrack, track) ||
                                 _lastSolvedPassNumber != passNumber ||
                                 Math.Abs(_lastSolvedNudgeOffset - nudgeOffset) > 1e-4 ||
                                 _lastSolvedHeadingSameWay != isHeadingSameWay ||
                                 _lastGuidanceMode != PassiveSteerGuidanceMode.TrackLine ||
                                 _lastMpcSolveEpochMs == 0;
            bool needsFreshAcquisition = _pendingFreshAcquisition || solveGap || targetChanged;

            double dtSec = _lastTractorDtSec;
            if (!needsFreshAcquisition && _lastMpcSolveEpochMs > 0 && _lastTractorEpochMs > _lastMpcSolveEpochMs)
            {
                dtSec = Math.Clamp((_lastTractorEpochMs - _lastMpcSolveEpochMs) * 0.001, 0.005, 0.50);
            }
            _lastMpcSolveEpochMs = _lastTractorEpochMs;

            var snap = _estimator.Current;
            if (needsFreshAcquisition)
            {
                preview.SetTravelDirection(isHeadingSameWay, lockDirection: true);
                _mpcController.BeginPassAcquisition(snap, preview, ResolveEffectiveMaxArticulationDeg(_configStore.Tool));
                _learner.ResetWindow();
                _pendingFreshAcquisition = false;
                _lastSolvedTrack = track;
                _lastSolvedPassNumber = passNumber;
                _lastSolvedNudgeOffset = nudgeOffset;
                _lastSolvedHeadingSameWay = isHeadingSameWay;
                _lastGuidanceMode = PassiveSteerGuidanceMode.TrackLine;
                _wasContourModeLastSolve = false;
            }
            else
            {
                _wasContourModeLastSolve = false;
            }

            var mpcResult = _mpcController.Solve(
                snap,
                preview,
                dtSec,
                trackMemory: _estimator.TrackMemory,
                terrainMap: _terrainSurface,
                mapCheckResult: _estimator.MapCheckService.LastResult);

            RecordMpcSolveMetricsLocked(PassiveSteerGuidanceMode.TrackLine, in mpcResult);
            _lastMpcResult = mpcResult;
            _latestWorkingPointErrorM = mpcResult.CurrentWorkingPointErrorM;
            _latestTractorCrossTrackM = mpcResult.CurrentTractorCrossTrackM;
            _latestAcquisitionPhase = mpcResult.AcquisitionPhase;
            _latestLeadInRefOffsetM = mpcResult.LeadInReferenceOffsetM;

            if (!mpcResult.IsValid || mpcResult.ShouldDisengageAutoSteer)
            {
                string reason = NormalizeDisengageReason(mpcResult.SafetyReason, SolverFaultReason);
                RecordSafetyDisengageLocked(
                    reason,
                    PassiveSteerGuidanceMode.TrackLine,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                RecordSafetyDisengageLocked(
                    endReason,
                    PassiveSteerGuidanceMode.TrackLine,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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

            // Acquisition-aware runaway working-point cross-track error safety bound
            if (HasExceededWorkingPointErrorBoundLocked(in mpcResult, in snap, needsFreshAcquisition))
            {
                RecordSafetyDisengageLocked(
                    RunawayWorkingPointErrorReason,
                    PassiveSteerGuidanceMode.TrackLine,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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

            ApplyBorrowedRollWarningLocked(in snap, ref curveWarningMessage);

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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public PassiveImplementGuidanceOutcome SolveTurnGuidance(
        IReadOnlyList<Vec3> turnPath,
        bool isReverse,
        out bool turnCompleted)
    {
        turnCompleted = false;
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            _isReverseThisCycle = isReverse;

            if (TryEvaluatePreSolveSafetyFaultLocked(out string safetyFault))
            {
                RecordSafetyDisengageLocked(safetyFault, PassiveSteerGuidanceMode.UTurn);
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

            if (turnPath == null || turnPath.Count < 2)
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
                    StatusMessage: null);
            }

            var preview = GetOrBuildTurnPreviewLocked(turnPath);

            bool solveGap = _lastMpcSolveEpochMs > 0 && (_lastTractorEpochMs - _lastMpcSolveEpochMs) > 600;
            bool needsInit = !_turnTrackingInitialized ||
                             solveGap ||
                             _lastGuidanceMode != PassiveSteerGuidanceMode.UTurn ||
                             _lastMpcSolveEpochMs == 0;

            double dtSec = _lastTractorDtSec;
            if (!needsInit && _lastMpcSolveEpochMs > 0 && _lastTractorEpochMs > _lastMpcSolveEpochMs)
            {
                dtSec = Math.Clamp((_lastTractorEpochMs - _lastMpcSolveEpochMs) * 0.001, 0.005, 0.50);
            }
            _lastMpcSolveEpochMs = _lastTractorEpochMs;

            var snap = _estimator.Current;
            if (needsInit)
            {
                _mpcController.BeginTurnTracking(snap, preview);
                _learner.ResetWindow();
                _turnTrackingInitialized = true;
                _lastGuidanceMode = PassiveSteerGuidanceMode.UTurn;
            }
            _wasContourModeLastSolve = false;

            var mpcResult = _mpcController.Solve(
                snap,
                preview,
                dtSec,
                trackMemory: _estimator.TrackMemory,
                terrainMap: _terrainSurface,
                mapCheckResult: _estimator.MapCheckService.LastResult,
                isTurnPath: true);

            RecordMpcSolveMetricsLocked(PassiveSteerGuidanceMode.UTurn, in mpcResult);
            _lastMpcResult = mpcResult;
            _latestWorkingPointErrorM = mpcResult.CurrentWorkingPointErrorM;
            _latestTractorCrossTrackM = mpcResult.CurrentTractorCrossTrackM;
            _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
            _latestLeadInRefOffsetM = 0.0;

            if (!mpcResult.IsValid || mpcResult.ShouldDisengageAutoSteer)
            {
                string reason = NormalizeDisengageReason(mpcResult.SafetyReason, SolverFaultReason);
                RecordSafetyDisengageLocked(
                    reason,
                    PassiveSteerGuidanceMode.UTurn,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            double maxWpErrM = Math.Max(0.10, _configStore.Tool.MaxWorkingPointErrorM);
            if (Math.Abs(mpcResult.CurrentWorkingPointErrorM) > maxWpErrM)
            {
                RecordSafetyDisengageLocked(
                    RunawayWorkingPointErrorReason,
                    PassiveSteerGuidanceMode.UTurn,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            string? statusMessage = null;
            ApplyBorrowedRollWarningLocked(in snap, ref statusMessage);

            turnCompleted = mpcResult.IsAtEndOfTrack;
            _lastCommandedSteerDeg = turnCompleted ? 0.0 : mpcResult.CommandedSteerAngleDeg;
            PublishLocked();

            return new PassiveImplementGuidanceOutcome(
                HasGuidance: !turnCompleted,
                HasLine: true,
                ShouldDisengage: false,
                IsAtEndOfTrack: turnCompleted,
                SteerAngleDeg: turnCompleted ? 0.0 : mpcResult.CommandedSteerAngleDeg,
                WorkingPointCrossTrackM: mpcResult.CurrentWorkingPointErrorM,
                TractorCrossTrackM: mpcResult.CurrentTractorCrossTrackM,
                DisengageReason: null,
                StatusMessage: statusMessage);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public PassiveImplementGuidanceOutcome SolveContourGuidance(
        IReadOnlyList<Vec3>? contourLine,
        int contourLineVersion,
        int contourStripNum,
        bool? contourLineSameWay,
        bool isReverse)
    {
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            _isReverseThisCycle = isReverse;

            if (TryEvaluatePreSolveSafetyFaultLocked(out string safetyFault))
            {
                RecordSafetyDisengageLocked(safetyFault, PassiveSteerGuidanceMode.Contour);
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

            var preview = GetOrBuildContourPreviewLocked(
                contourLine,
                contourLineVersion,
                contourStripNum,
                out GuidanceLinePreview? previousPreview,
                out bool rebuilt);

            if (preview == null)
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
                    StatusMessage: null);
            }

            var snap = _estimator.Current;
            bool resolvedForward;
            if (contourLineSameWay.HasValue)
            {
                resolvedForward = contourLineSameWay.Value;
                preview.SetTravelDirection(resolvedForward, lockDirection: true);
            }
            else if (rebuilt || !preview.IsDirectionLocked)
            {
                resolvedForward = preview.AcquireDirectionFromHeading(
                    snap.TractorAxleE,
                    snap.TractorAxleN,
                    snap.TractorHeadingRad,
                    lockDirection: true);
            }
            else
            {
                resolvedForward = preview.IsTravelingForward;
            }

            bool solveGap = _lastMpcSolveEpochMs > 0 && (_lastTractorEpochMs - _lastMpcSolveEpochMs) > 600;
            bool freshEngageOrModeSwitch = _pendingFreshAcquisition ||
                                           !_wasContourModeLastSolve ||
                                           solveGap ||
                                           _lastMpcSolveEpochMs == 0;
            bool directionFlipped = !freshEngageOrModeSwitch &&
                                    rebuilt &&
                                    previousPreview != null &&
                                    (resolvedForward != previousPreview.IsTravelingForward);
            bool stripJumped = !freshEngageOrModeSwitch &&
                               _lastSolvedContourStripNum >= 0 &&
                               contourStripNum >= 0 &&
                               contourStripNum != _lastSolvedContourStripNum &&
                               Math.Abs(preview.Project(snap.WorkingPointE, snap.WorkingPointN, hintSegmentIndex: -1).SignedCrossTrackM) >= 0.35;
            bool needsFreshAcquisition = freshEngageOrModeSwitch || directionFlipped || stripJumped;

            double dtSec = _lastTractorDtSec;
            if (!needsFreshAcquisition && _lastMpcSolveEpochMs > 0 && _lastTractorEpochMs > _lastMpcSolveEpochMs)
            {
                dtSec = Math.Clamp((_lastTractorEpochMs - _lastMpcSolveEpochMs) * 0.001, 0.005, 0.50);
            }
            _lastMpcSolveEpochMs = _lastTractorEpochMs;

            if (needsFreshAcquisition)
            {
                _mpcController.BeginPassAcquisition(snap, preview, ResolveEffectiveMaxArticulationDeg(_configStore.Tool));
                _learner.ResetWindow();
                _pendingFreshAcquisition = false;
                _lastSolvedTrack = null;
            }
            else if (rebuilt && previousPreview != null)
            {
                _mpcController.RebaseSlidingPath(in snap, previousPreview, preview);
            }

            _wasContourModeLastSolve = true;
            _lastGuidanceMode = PassiveSteerGuidanceMode.Contour;
            _lastSolvedContourStripNum = contourStripNum;

            var mpcResult = _mpcController.Solve(
                snap,
                preview,
                dtSec,
                trackMemory: _estimator.TrackMemory,
                terrainMap: _terrainSurface,
                mapCheckResult: _estimator.MapCheckService.LastResult);

            RecordMpcSolveMetricsLocked(PassiveSteerGuidanceMode.Contour, in mpcResult);
            _lastMpcResult = mpcResult;
            _latestWorkingPointErrorM = mpcResult.CurrentWorkingPointErrorM;
            _latestTractorCrossTrackM = mpcResult.CurrentTractorCrossTrackM;
            _latestAcquisitionPhase = mpcResult.AcquisitionPhase;
            _latestLeadInRefOffsetM = mpcResult.LeadInReferenceOffsetM;

            if (!mpcResult.IsValid || mpcResult.ShouldDisengageAutoSteer)
            {
                string reason = NormalizeDisengageReason(mpcResult.SafetyReason, SolverFaultReason);
                RecordSafetyDisengageLocked(
                    reason,
                    PassiveSteerGuidanceMode.Contour,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            if (mpcResult.IsAtEndOfTrack)
            {
                string endReason = Pipeline.GpsPipelineService.ContourEndReason;
                RecordSafetyDisengageLocked(
                    endReason,
                    PassiveSteerGuidanceMode.Contour,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            // Acquisition-aware runaway working-point cross-track error safety bound
            if (HasExceededWorkingPointErrorBoundLocked(in mpcResult, in snap, needsFreshAcquisition))
            {
                RecordSafetyDisengageLocked(
                    RunawayWorkingPointErrorReason,
                    PassiveSteerGuidanceMode.Contour,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            string? statusMessage = null;
            ApplyBorrowedRollWarningLocked(in snap, ref statusMessage);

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
                StatusMessage: statusMessage);
        }
    }

    public bool UpdateContourFreeDrivePreview(
        IReadOnlyList<Vec3>? contourLine,
        int contourLineVersion,
        int contourStripNum,
        bool? contourLineSameWay,
        out double workingPointCrossTrackM)
    {
        workingPointCrossTrackM = 0.0;
        if (!IsPassiveSteerActive)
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

            var preview = GetOrBuildContourPreviewLocked(
                contourLine,
                contourLineVersion,
                contourStripNum,
                out _,
                out bool rebuilt);
            if (preview == null)
            {
                return false;
            }

            if (contourLineSameWay.HasValue)
            {
                preview.SetTravelDirection(contourLineSameWay.Value, lockDirection: true);
            }
            else if (rebuilt || !preview.IsDirectionLocked)
            {
                preview.AcquireDirectionFromHeading(
                    snap.TractorAxleE,
                    snap.TractorAxleN,
                    snap.TractorHeadingRad,
                    lockDirection: true);
            }

            var wpProj = preview.Project(snap.WorkingPointE, snap.WorkingPointN);
            var trProj = preview.Project(snap.TractorAxleE, snap.TractorAxleN);
            _latestWorkingPointErrorM = wpProj.SignedCrossTrackM;
            _latestTractorCrossTrackM = trProj.SignedCrossTrackM;
            workingPointCrossTrackM = _latestWorkingPointErrorM;
            PublishLocked();
            return true;
        }
    }

    private GuidanceLinePreview? GetOrBuildContourPreviewLocked(
        IReadOnlyList<Vec3>? contourLine,
        int contourLineVersion,
        int contourStripNum,
        out GuidanceLinePreview? previousPreview,
        out bool rebuilt)
    {
        previousPreview = _cachedContourPreview;
        rebuilt = false;

        if (contourLine == null || contourLine.Count < 2)
        {
            return null;
        }

        Vec3 first = contourLine[0];
        Vec3 mid = contourLine[contourLine.Count / 2];
        Vec3 last = contourLine[contourLine.Count - 1];

        bool cacheHit = _cachedContourPreview != null &&
                        _cachedContourPointCount == contourLine.Count &&
                        (contourLineVersion >= 0
                            ? _cachedContourLineVersion == contourLineVersion &&
                              _cachedContourStripNum == contourStripNum
                            : _cachedContourFirstE == first.Easting &&
                              _cachedContourFirstN == first.Northing &&
                              _cachedContourMidE == mid.Easting &&
                              _cachedContourMidN == mid.Northing &&
                              _cachedContourLastE == last.Easting &&
                              _cachedContourLastN == last.Northing);
        if (cacheHit)
        {
            return _cachedContourPreview;
        }

        try
        {
            var preview = GuidanceLinePreview.FromCurve(contourLine, isClosed: false);
            _cachedContourPreview = preview;
            _cachedContourLineVersion = contourLineVersion;
            _cachedContourStripNum = contourStripNum;
            _cachedContourPointCount = contourLine.Count;
            _cachedContourFirstE = first.Easting;
            _cachedContourFirstN = first.Northing;
            _cachedContourMidE = mid.Easting;
            _cachedContourMidN = mid.Northing;
            _cachedContourLastE = last.Easting;
            _cachedContourLastN = last.Northing;
            rebuilt = true;
            return preview;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private GuidanceLinePreview GetOrBuildTurnPreviewLocked(IReadOnlyList<Vec3> turnPath)
    {
        int count = turnPath.Count;
        var first = turnPath[0];
        var last = turnPath[count - 1];

        if (_cachedTurnPreview != null &&
            ReferenceEquals(_cachedTurnPathRef, turnPath) &&
            _cachedTurnPathCount == count &&
            _cachedTurnPathFirstE == first.Easting &&
            _cachedTurnPathFirstN == first.Northing &&
            _cachedTurnPathLastE == last.Easting &&
            _cachedTurnPathLastN == last.Northing)
        {
            return _cachedTurnPreview;
        }

        var preview = GuidanceLinePreview.FromCurve(turnPath, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        _cachedTurnPathRef = turnPath;
        _cachedTurnPathCount = count;
        _cachedTurnPathFirstE = first.Easting;
        _cachedTurnPathFirstN = first.Northing;
        _cachedTurnPathLastE = last.Easting;
        _cachedTurnPathLastN = last.Northing;
        _cachedTurnPreview = preview;
        _turnTrackingInitialized = false;
        return preview;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public PassiveImplementGuidanceOutcome SolveRecordedPathGuidance(
        RecordedRouteGuide recordedPath,
        bool isReverse)
    {
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            _isReverseThisCycle = isReverse;

            if (TryEvaluatePreSolveSafetyFaultLocked(out string safetyFault))
            {
                RecordSafetyDisengageLocked(safetyFault, PassiveSteerGuidanceMode.RecordedPath);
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

            var adapter = recordedPath != null ? GetOrBuildRecordedAdapterLocked(recordedPath) : null;
            if (adapter == null)
            {
                string endReason = Pipeline.GpsPipelineService.RecordedPathEndReason;
                RecordSafetyDisengageLocked(endReason, PassiveSteerGuidanceMode.RecordedPath);
                PublishLocked();
                return new PassiveImplementGuidanceOutcome(
                    HasGuidance: false,
                    HasLine: false,
                    ShouldDisengage: true,
                    IsAtEndOfTrack: true,
                    SteerAngleDeg: 0.0,
                    WorkingPointCrossTrackM: 0.0,
                    TractorCrossTrackM: 0.0,
                    DisengageReason: endReason,
                    StatusMessage: null);
            }

            bool solveGap = _lastMpcSolveEpochMs > 0 && (_lastTractorEpochMs - _lastMpcSolveEpochMs) > 600;
            bool targetChanged = !ReferenceEquals(_lastSolvedRecordedGuide, recordedPath) ||
                                 _lastGuidanceMode != PassiveSteerGuidanceMode.RecordedPath ||
                                 _wasContourModeLastSolve ||
                                 _lastMpcSolveEpochMs == 0;
            bool needsFreshAcquisition = _pendingFreshAcquisition || solveGap || targetChanged;

            double dtSec = _lastTractorDtSec;
            if (!needsFreshAcquisition && _lastMpcSolveEpochMs > 0 && _lastTractorEpochMs > _lastMpcSolveEpochMs)
            {
                dtSec = Math.Clamp((_lastTractorEpochMs - _lastMpcSolveEpochMs) * 0.001, 0.005, 0.50);
            }
            _lastMpcSolveEpochMs = _lastTractorEpochMs;

            var snap = _estimator.Current;
            if (needsFreshAcquisition)
            {
                _mpcController.BeginRecordedRouteAcquisition(
                    snap,
                    adapter.Preview,
                    _recordedProgressSegHint,
                    ResolveEffectiveMaxArticulationDeg(_configStore.Tool));
                _learner.ResetWindow();
                _pendingFreshAcquisition = false;
                _lastSolvedRecordedGuide = recordedPath;
                _lastGuidanceMode = PassiveSteerGuidanceMode.RecordedPath;
                _wasContourModeLastSolve = false;
            }

            var mpcResult = _mpcController.Solve(
                snap,
                adapter.Preview,
                dtSec,
                trackMemory: _estimator.TrackMemory,
                terrainMap: _terrainSurface,
                mapCheckResult: _estimator.MapCheckService.LastResult,
                isTurnPath: false,
                useMonotonicProjection: true);

            RecordMpcSolveMetricsLocked(PassiveSteerGuidanceMode.RecordedPath, in mpcResult);
            _recordedProgressSegHint = Math.Max(0, _mpcController.LastTractorSegmentHint);
            _lastMpcResult = mpcResult;
            _latestWorkingPointErrorM = mpcResult.CurrentWorkingPointErrorM;
            _latestTractorCrossTrackM = mpcResult.CurrentTractorCrossTrackM;
            _latestAcquisitionPhase = mpcResult.AcquisitionPhase;
            _latestLeadInRefOffsetM = mpcResult.LeadInReferenceOffsetM;

            if (!mpcResult.IsValid || mpcResult.ShouldDisengageAutoSteer)
            {
                string reason = NormalizeDisengageReason(mpcResult.SafetyReason, SolverFaultReason);
                RecordSafetyDisengageLocked(
                    reason,
                    PassiveSteerGuidanceMode.RecordedPath,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            if (mpcResult.IsAtEndOfTrack)
            {
                string endReason = Pipeline.GpsPipelineService.RecordedPathEndReason;
                RecordSafetyDisengageLocked(
                    endReason,
                    PassiveSteerGuidanceMode.RecordedPath,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            if (HasExceededWorkingPointErrorBoundLocked(in mpcResult, in snap, needsFreshAcquisition))
            {
                RecordSafetyDisengageLocked(
                    RunawayWorkingPointErrorReason,
                    PassiveSteerGuidanceMode.RecordedPath,
                    mpcResult.CurrentWorkingPointErrorM,
                    mpcResult.CurrentTractorCrossTrackM);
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
                    StatusMessage: null);
            }

            string? statusMsg = null;
            ApplyBorrowedRollWarningLocked(in snap, ref statusMsg);

            _lastCommandedSteerDeg = mpcResult.CommandedSteerAngleDeg;
            PublishLocked();
            return new PassiveImplementGuidanceOutcome(
                HasGuidance: true,
                HasLine: true,
                ShouldDisengage: false,
                IsAtEndOfTrack: false,
                SteerAngleDeg: mpcResult.CommandedSteerAngleDeg,
                WorkingPointCrossTrackM: mpcResult.CurrentWorkingPointErrorM,
                TractorCrossTrackM: mpcResult.CurrentTractorCrossTrackM,
                DisengageReason: null,
                StatusMessage: statusMsg);
        }
    }

    public bool UpdateRecordedPathFreeDrivePreview(
        RecordedRouteGuide recordedPath,
        out double workingPointCrossTrackM)
    {
        workingPointCrossTrackM = 0.0;
        if (!IsPassiveSteerActive || recordedPath == null)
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

            var adapter = GetOrBuildRecordedAdapterLocked(recordedPath);
            if (adapter == null)
            {
                return false;
            }

            var trProj = adapter.Preview.ProjectMonotonicByDistance(
                snap.TractorAxleE,
                snap.TractorAxleN,
                _recordedProgressSegHint,
                backMeters: 4.0,
                forwardMeters: 16.0,
                referenceHeadingRad: snap.TractorHeadingRad,
                maxHeadingDiffRad: 1.55);

            if (Math.Abs(trProj.SignedCrossTrackM) > 12.0)
            {
                trProj = adapter.Preview.ProjectHeadingAware(
                    snap.TractorAxleE,
                    snap.TractorAxleN,
                    snap.TractorHeadingRad,
                    maxHeadingDiffRad: 1.55);
            }

            _recordedProgressSegHint = trProj.SegmentIndex;

            var wpProj = adapter.Preview.ProjectMonotonicByDistance(
                snap.WorkingPointE,
                snap.WorkingPointN,
                trProj.SegmentIndex,
                backMeters: 16.0,
                forwardMeters: 8.0,
                referenceHeadingRad: snap.WorkingPointHeadingRad,
                maxHeadingDiffRad: 1.55);

            _latestWorkingPointErrorM = wpProj.SignedCrossTrackM;
            _latestTractorCrossTrackM = trProj.SignedCrossTrackM;
            workingPointCrossTrackM = _latestWorkingPointErrorM;
            PublishLocked();
            return true;
        }
    }

    private RecordedRoutePreviewAdapter? GetOrBuildRecordedAdapterLocked(RecordedRouteGuide recordedPath)
    {
        if (ReferenceEquals(_cachedRecordedGuideRef, recordedPath))
        {
            return _cachedRecordedAdapter;
        }

        var adapter = recordedPath.GetPreviewAdapter();
        _cachedRecordedGuideRef = recordedPath;
        _cachedRecordedAdapter = adapter;
        _recordedProgressSegHint = adapter?.StartSegmentIndex ?? 0;
        _lastSolvedRecordedGuide = null;
        return adapter;
    }

    private void ResetAcquisitionSafetyBoundsLocked()
    {
        _acquisitionPeakCaptureM = 0.0;
        _acquisitionSteepSwingMarginM = 0.0;
        _prevAcquiringWpErrM = 0.0;
        _hasPrevAcquiringWpErr = false;
    }

    private bool HasExceededWorkingPointErrorBoundLocked(
        in ImplementMpcSolveResult mpcResult,
        in ImplementEstimatorSnapshot snap,
        bool needsFreshAcquisition)
    {
        double maxWpErrM = Math.Max(0.10, _configStore.Tool.MaxWorkingPointErrorM);
        double maxCaptureM = _mpcController.LeadInPlanner.ComputeEffectiveMaxCaptureOffsetM(maxWpErrM);

        if (needsFreshAcquisition)
        {
            double effectiveCaptureM = _mpcController.LeadInPlanner.ComputeHighlightedPassCaptureOffsetM(
                maxWpErrM,
                mpcResult.CurrentTractorCrossTrackM,
                _mpcController.LeadInPlanner.InitialTractorHeadingErrorRad,
                snap.GroundSpeedMs,
                _configStore.AutoSteer.NextGuidanceTime);
            if (Math.Abs(mpcResult.CurrentWorkingPointErrorM) > effectiveCaptureM)
            {
                return true;
            }

            _acquisitionPeakCaptureM = Math.Max(effectiveCaptureM, Math.Abs(mpcResult.CurrentWorkingPointErrorM));
            double initHeadingOffRad = Math.Max(
                Math.Abs(_mpcController.LeadInPlanner.InitialTractorHeadingErrorRad),
                Math.Abs(_mpcController.LeadInPlanner.InitialImplementHeadingErrorRad));
            double rigTrailM = _chainConfig.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor
                ? (_chainConfig.TractorHitchLength +
                   _chainConfig.TankHitchLength +
                   _chainConfig.TankRearHitch +
                   _chainConfig.ImplementHitchLength +
                   _chainConfig.ToolToPivot)
                : 0.0;
            _acquisitionSteepSwingMarginM = initHeadingOffRad > (25.0 * Math.PI / 180.0)
                ? Math.Min(4.5, (0.40 * rigTrailM + 1.5) * Math.Sin(Math.Min(initHeadingOffRad, Math.PI * 0.5)))
                : 0.0;
            _prevAcquiringWpErrM = mpcResult.CurrentWorkingPointErrorM;
            _hasPrevAcquiringWpErr = true;
        }

        if (mpcResult.AcquisitionPhase == PassAcquisitionPhase.Acquiring)
        {
            double corridorLo = Math.Min(0.0, mpcResult.LeadInReferenceOffsetM);
            double corridorHi = Math.Max(0.0, mpcResult.LeadInReferenceOffsetM);
            double activeTrackingErrM = mpcResult.CurrentWorkingPointErrorM < corridorLo
                ? (mpcResult.CurrentWorkingPointErrorM - corridorLo)
                : (mpcResult.CurrentWorkingPointErrorM > corridorHi
                    ? (mpcResult.CurrentWorkingPointErrorM - corridorHi)
                    : 0.0);

            bool exceededSuddenJump = !needsFreshAcquisition &&
                                      _hasPrevAcquiringWpErr &&
                                      Math.Abs(mpcResult.CurrentWorkingPointErrorM - _prevAcquiringWpErrM) > maxWpErrM;
            _prevAcquiringWpErrM = mpcResult.CurrentWorkingPointErrorM;
            _hasPrevAcquiringWpErr = true;

            double activeBoundM = maxWpErrM + _acquisitionSteepSwingMarginM;
            bool exceededTrackingBound = Math.Abs(activeTrackingErrM) > activeBoundM || exceededSuddenJump;
            double outerLimitM = Math.Max(maxCaptureM, _acquisitionPeakCaptureM) + maxWpErrM;
            bool exceededOuterCorridor = Math.Abs(mpcResult.CurrentWorkingPointErrorM) > outerLimitM;

            return exceededTrackingBound || exceededOuterCorridor;
        }

        ResetAcquisitionSafetyBoundsLocked();
        return Math.Abs(mpcResult.CurrentWorkingPointErrorM) > maxWpErrM;
    }

    private void ApplyBorrowedRollWarningLocked(in ImplementEstimatorSnapshot snap, ref string? statusMessage)
    {
        bool isJointed = _chainConfig.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;
        bool usingBorrowedRoll = isJointed &&
                                 snap.ActiveRollSource != ImplementRollSource.Sensor &&
                                 (snap.ActiveRollSource == ImplementRollSource.BorrowedFromTractor ||
                                  snap.OperatorWarningRequired);
        if (usingBorrowedRoll && !_borrowedRollWarnedThisSession)
        {
            _borrowedRollWarnedThisSession = true;
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning("[PassiveImplementSteer] {Warning}", BorrowedRollWarningMessage);
            }
            statusMessage ??= BorrowedRollWarningMessage;
        }
    }

    public bool UpdateFreeDrivePreview(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        out double workingPointCrossTrackM)
    {
        workingPointCrossTrackM = 0.0;
        if (!IsPassiveSteerActive)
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

    public PassiveImplementSteerDiagnostics GetDiagnosticsSnapshot()
    {
        lock (_syncLock)
        {
            var telemetry = BuildTelemetryLocked();

            double meanSolveMs = _totalSolveCount > 0 ? _solveTimeSumMs / _totalSolveCount : 0.0;
            double p50SolveMs = ComputeHistogramPercentile(_solveTimeHist, _totalSolveCount, SolveTimeHistBinWidthMs, 0.50, _solveTimeMaxMs);
            double p95SolveMs = ComputeHistogramPercentile(_solveTimeHist, _totalSolveCount, SolveTimeHistBinWidthMs, 0.95, _solveTimeMaxMs);

            var solverTiming = new PassiveSteerSolverTimingStats(
                TotalSolves: _totalSolveCount,
                LineSolves: _lineSolveCount,
                TurnSolves: _turnSolveCount,
                ContourSolves: _contourSolveCount,
                RecordedPathSolves: _recordedSolveCount,
                LastSolveTimeMs: _lastSolveTimeMs,
                MeanSolveTimeMs: meanSolveMs,
                P50SolveTimeMs: p50SolveMs,
                P95SolveTimeMs: p95SolveMs,
                MaxSolveTimeMs: _solveTimeMaxMs,
                Over2MsCount: _solveOver2MsCount,
                LastSqpIterations: _lastSqpIterations,
                MaxSqpIterations: _maxSqpIterations);

            var allRes = BuildResidualStats(
                _allWpResHist, _allWpResCount, _allWpResSumAbsM, _allWpResSumSqM2, _allWpResMaxAbsM);
            var onPassRes = BuildResidualStats(
                _onPassWpResHist, _onPassWpResCount, _onPassWpResSumAbsM, _onPassWpResSumSqM2, _onPassWpResMaxAbsM);

            var transitions = CopyRingOldestFirst(
                _rollTransitionRing, _rollTransitionHead, _rollTransitionCountInRing);
            var disengages = CopyRingOldestFirst(
                _disengageRing, _disengageHead, _disengageCountInRing);

            return new PassiveImplementSteerDiagnostics(
                Telemetry: telemetry,
                ReceiverRemoteAddress: _implementReceiverService.RemoteAddress,
                ActiveMode: _lastGuidanceMode,
                UpdateCycleCount: _updateCycleCount,
                CyclesRollSensor: _cyclesRollSensor,
                CyclesRollBorrowed: _cyclesRollBorrowed,
                CyclesRollNone: _cyclesRollNone,
                RollTransitionCount: _rollTransitionTotalCount,
                TotalDisengageCount: _totalDisengageCount,
                SolverTiming: solverTiming,
                AllWorkingPointResiduals: allRes,
                OnPassWorkingPointResiduals: onPassRes,
                RecentRollTransitions: transitions,
                RecentDisengages: disengages,
                ImplementGpDiagnostics: _learner.ImplementGpCandidate.GetDiagnostics(),
                TractorGpDiagnostics: _learner.TractorRearGpCandidate.GetDiagnostics());
        }
    }

    private static string NormalizeDisengageReason(string? reason, string fallback)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return fallback;
        }

        string trimmed = reason.Trim();
        return trimmed.StartsWith("AutoSteer disengaged", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "AutoSteer disengaged - " + trimmed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordRollCycleAndTransitionLocked(in ImplementEstimatorSnapshot snap)
    {
        _updateCycleCount++;
        var current = snap.ActiveRollSource;
        switch (current)
        {
            case ImplementRollSource.Sensor:
                _cyclesRollSensor++;
                break;
            case ImplementRollSource.BorrowedFromTractor:
                _cyclesRollBorrowed++;
                break;
            default:
                _cyclesRollNone++;
                break;
        }

        if (current != _lastObservedRollSource)
        {
            RecordRollTransitionSlowLocked(_lastObservedRollSource, current, in snap);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RecordRollTransitionSlowLocked(
        ImplementRollSource fromSource,
        ImplementRollSource toSource,
        in ImplementEstimatorSnapshot snap)
    {
        double fixAgeSec = double.IsFinite(snap.ImplementFixAgeSec) ? snap.ImplementFixAgeSec : -1.0;
        var entry = new PassiveSteerRollTransition(
            UtcEpochMs: _lastTractorEpochMs,
            FromSource: fromSource,
            ToSource: toSource,
            HealthStatus: snap.HealthStatus,
            ImplementFixAgeSec: fixAgeSec);

        _rollTransitionRing[_rollTransitionHead] = entry;
        _rollTransitionHead = (_rollTransitionHead + 1) % DiagnosticRingCapacity;
        if (_rollTransitionCountInRing < DiagnosticRingCapacity)
        {
            _rollTransitionCountInRing++;
        }
        _rollTransitionTotalCount++;
        _lastObservedRollSource = toSource;

        if (toSource == ImplementRollSource.Sensor)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "[PassiveImplementSteer] Roll source transition: {From} -> {To} (health={Health}, implFixAge={FixAge:F2}s)",
                    fromSource, toSource, snap.HealthStatus, fixAgeSec);
            }
        }
        else if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "[PassiveImplementSteer] Roll source transition: {From} -> {To} (health={Health}, implFixAge={FixAge:F2}s)",
                fromSource, toSource, snap.HealthStatus, fixAgeSec);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordMpcSolveMetricsLocked(PassiveSteerGuidanceMode mode, in ImplementMpcSolveResult mpcResult)
    {
        _totalSolveCount++;
        switch (mode)
        {
            case PassiveSteerGuidanceMode.TrackLine:
                _lineSolveCount++;
                break;
            case PassiveSteerGuidanceMode.UTurn:
                _turnSolveCount++;
                break;
            case PassiveSteerGuidanceMode.Contour:
                _contourSolveCount++;
                break;
            case PassiveSteerGuidanceMode.RecordedPath:
                _recordedSolveCount++;
                break;
        }

        double ms = double.IsFinite(mpcResult.SolveTimeMs) && mpcResult.SolveTimeMs >= 0.0
            ? mpcResult.SolveTimeMs
            : 0.0;
        _lastSolveTimeMs = ms;
        _solveTimeSumMs += ms;
        if (ms > _solveTimeMaxMs) _solveTimeMaxMs = ms;
        if (ms > 2.0) _solveOver2MsCount++;

        int tBin = (int)(ms / SolveTimeHistBinWidthMs);
        if (tBin >= SolveTimeHistBins) tBin = SolveTimeHistBins - 1;
        if (tBin < 0) tBin = 0;
        _solveTimeHist[tBin]++;

        _lastSqpIterations = mpcResult.SqpIterations;
        if (mpcResult.SqpIterations > _maxSqpIterations) _maxSqpIterations = mpcResult.SqpIterations;

        if (mpcResult.IsValid && double.IsFinite(mpcResult.CurrentWorkingPointErrorM))
        {
            double absErr = Math.Abs(mpcResult.CurrentWorkingPointErrorM);
            int rBin = (int)(absErr / ResidualHistBinWidthM);
            if (rBin >= ResidualHistBins) rBin = ResidualHistBins - 1;
            if (rBin < 0) rBin = 0;

            _allWpResCount++;
            _allWpResSumAbsM += absErr;
            _allWpResSumSqM2 += absErr * absErr;
            if (absErr > _allWpResMaxAbsM) _allWpResMaxAbsM = absErr;
            _allWpResHist[rBin]++;

            if (mpcResult.AcquisitionPhase == PassAcquisitionPhase.OnPass)
            {
                _onPassWpResCount++;
                _onPassWpResSumAbsM += absErr;
                _onPassWpResSumSqM2 += absErr * absErr;
                if (absErr > _onPassWpResMaxAbsM) _onPassWpResMaxAbsM = absErr;
                _onPassWpResHist[rBin]++;
            }
        }
    }

    private static PassiveSteerResidualStats BuildResidualStats(
        int[] hist,
        long count,
        double sumAbsM,
        double sumSqM2,
        double maxAbsM)
    {
        if (count <= 0)
        {
            return new PassiveSteerResidualStats(0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }

        double rms = Math.Sqrt(sumSqM2 / count);
        double meanAbs = sumAbsM / count;
        double p50 = ComputeHistogramPercentile(hist, count, ResidualHistBinWidthM, 0.50, maxAbsM);
        double p95 = ComputeHistogramPercentile(hist, count, ResidualHistBinWidthM, 0.95, maxAbsM);
        return new PassiveSteerResidualStats(count, rms, meanAbs, p50, p95, maxAbsM);
    }

    private static double ComputeHistogramPercentile(
        int[] hist,
        long totalCount,
        double binWidth,
        double percentile,
        double exactMax)
    {
        if (totalCount <= 0)
        {
            return 0.0;
        }

        long target = Math.Max(1L, (long)Math.Ceiling(totalCount * percentile));
        long cumulative = 0;
        for (int i = 0; i < hist.Length; i++)
        {
            cumulative += hist[i];
            if (cumulative >= target)
            {
                double upper = i == hist.Length - 1 ? exactMax : (i + 1) * binWidth;
                return Math.Min(upper, exactMax);
            }
        }

        return exactMax;
    }

    private static T[] CopyRingOldestFirst<T>(T[] ring, int head, int count)
    {
        if (count <= 0)
        {
            return Array.Empty<T>();
        }

        var result = new T[count];
        int start = (head - count + ring.Length) % ring.Length;
        for (int i = 0; i < count; i++)
        {
            result[i] = ring[(start + i) % ring.Length];
        }
        return result;
    }

    private void ResetDiagnosticSessionLocked()
    {
        Array.Clear(_rollTransitionRing, 0, _rollTransitionRing.Length);
        _rollTransitionHead = 0;
        _rollTransitionCountInRing = 0;
        _rollTransitionTotalCount = 0;
        _lastObservedRollSource = ImplementRollSource.None;

        Array.Clear(_disengageRing, 0, _disengageRing.Length);
        _disengageHead = 0;
        _disengageCountInRing = 0;
        _totalDisengageCount = 0;

        _updateCycleCount = 0;
        _cyclesRollSensor = 0;
        _cyclesRollBorrowed = 0;
        _cyclesRollNone = 0;

        Array.Clear(_solveTimeHist, 0, _solveTimeHist.Length);
        _totalSolveCount = 0;
        _lineSolveCount = 0;
        _turnSolveCount = 0;
        _contourSolveCount = 0;
        _recordedSolveCount = 0;
        _solveOver2MsCount = 0;
        _solveTimeSumMs = 0.0;
        _solveTimeMaxMs = 0.0;
        _lastSolveTimeMs = 0.0;
        _lastSqpIterations = 0;
        _maxSqpIterations = 0;

        Array.Clear(_allWpResHist, 0, _allWpResHist.Length);
        _allWpResCount = 0;
        _allWpResSumAbsM = 0.0;
        _allWpResSumSqM2 = 0.0;
        _allWpResMaxAbsM = 0.0;

        Array.Clear(_onPassWpResHist, 0, _onPassWpResHist.Length);
        _onPassWpResCount = 0;
        _onPassWpResSumAbsM = 0.0;
        _onPassWpResSumSqM2 = 0.0;
        _onPassWpResMaxAbsM = 0.0;
    }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long NormalizeImplementEpochMsLocked(in ImplementGpsPacket pkt, long referenceTractorEpochMs)
    {
        long implEpochMs = pkt.UtcEpochMs;
        if (implEpochMs <= 0 && referenceTractorEpochMs > 0)
        {
            return referenceTractorEpochMs;
        }
        if (!pkt.HasLocalCoordinates && referenceTractorEpochMs > 0)
        {
            long diffMs = implEpochMs - referenceTractorEpochMs;
            if (Math.Abs(Math.Abs(diffMs) - 86_400_000L) < 60_000L)
            {
                implEpochMs -= Math.Sign(diffMs) * 86_400_000L;
            }
        }
        return implEpochMs;
    }

    private void FeedImplementPacketLocked(
        in ImplementGpsPacket pkt,
        LocalPlane? activePlane,
        double driftE,
        double driftN,
        long referenceTractorEpochMs)
    {
        _latestImplFixQuality = pkt.FixQuality;
        long implEpochMs = NormalizeImplementEpochMsLocked(in pkt, referenceTractorEpochMs);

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
            UtcEpochMs: implEpochMs,
            Easting: easting,
            Northing: northing,
            AltitudeM: pkt.Altitude,
            GroundElevationM: groundElevM,
            HeadingRad: ImplementJointGeometry.NormalizeAngle(pkt.HeadingDeg * DegToRad),
            RollRad: rollRad,
            PitchRad: pitchRad,
            SpeedMs: pkt.SpeedMps,
            IsRtkFixed: pkt.FixQuality == 4,
            RollSource: rollSource,
            HasDualHeading: pkt.HasDualHeading);

        double? implYawRadS = (pkt.ImuValid && Math.Abs(pkt.YawRateDegS) < 360.0)
            ? pkt.YawRateDegS * DegToRad
            : null;

        _estimator.UpdateImplementFix(implFix, implYawRadS, _terrainSurface);
    }

    private void FeedSimulatedImplementFixLocked(
        long tractorEpochMs,
        double antennaE,
        double antennaN,
        double tractorHeadingRad,
        double tractorRollRad,
        double tractorGroundElev,
        double speedMs)
    {
        var (tractorAxleE, tractorAxleN) = ImplementJointGeometry.DeprojectTractorAntennaToAxle(
            _chainConfig, antennaE, antennaN, tractorHeadingRad, tractorRollRad);
        var (hitchE, hitchN) = ImplementJointGeometry.GetTractorHitchPosition(
            _chainConfig, tractorAxleE, tractorAxleN, tractorHeadingRad);

        double implLength = Math.Max(0.1, _chainConfig.ImplementHitchLength);
        double tankLength = Math.Max(0.1, _chainConfig.TankHitchLength);
        double tankRearHitch = _chainConfig.TankRearHitch;

        bool needsInit = !_simImplInitialized ||
                         !double.IsFinite(_simLastHitchE) ||
                         !double.IsFinite(_simLastHitchN) ||
                         Math.Sqrt((hitchE - _simLastHitchE) * (hitchE - _simLastHitchE) +
                                   (hitchN - _simLastHitchN) * (hitchN - _simLastHitchN)) > 20.0;

        double implAxleE;
        double implAxleN;

        if (needsInit)
        {
            _simTankHeadingRad = tractorHeadingRad;
            _simImplHeadingRad = tractorHeadingRad;
            _simImplInitialized = true;

            if (_chainConfig.LinkageType == ImplementLinkageType.TowBetweenTractor)
            {
                double tankE = hitchE - Math.Sin(_simTankHeadingRad) * tankLength;
                double tankN = hitchN - Math.Cos(_simTankHeadingRad) * tankLength;
                double tankRearE = tankE - Math.Sin(_simTankHeadingRad) * tankRearHitch;
                double tankRearN = tankN - Math.Cos(_simTankHeadingRad) * tankRearHitch;
                implAxleE = tankRearE - Math.Sin(_simImplHeadingRad) * implLength;
                implAxleN = tankRearN - Math.Cos(_simImplHeadingRad) * implLength;
            }
            else
            {
                implAxleE = hitchE - Math.Sin(_simImplHeadingRad) * implLength;
                implAxleN = hitchN - Math.Cos(_simImplHeadingRad) * implLength;
            }
        }
        else if (_chainConfig.LinkageType == ImplementLinkageType.TowBetweenTractor)
        {
            double prevTankE = _simLastHitchE - Math.Sin(_simTankHeadingRad) * tankLength;
            double prevTankN = _simLastHitchN - Math.Cos(_simTankHeadingRad) * tankLength;
            double prevTankRearE = prevTankE - Math.Sin(_simTankHeadingRad) * tankRearHitch;
            double prevTankRearN = prevTankN - Math.Cos(_simTankHeadingRad) * tankRearHitch;
            double prevImplE = prevTankRearE - Math.Sin(_simImplHeadingRad) * implLength;
            double prevImplN = prevTankRearN - Math.Cos(_simImplHeadingRad) * implLength;

            double dTankE = hitchE - prevTankE;
            double dTankN = hitchN - prevTankN;
            if (dTankE * dTankE + dTankN * dTankN > 1e-12)
            {
                _simTankHeadingRad = ImplementJointGeometry.NormalizeAngle(Math.Atan2(dTankE, dTankN));
            }

            double tankE = hitchE - Math.Sin(_simTankHeadingRad) * tankLength;
            double tankN = hitchN - Math.Cos(_simTankHeadingRad) * tankLength;
            double tankRearE = tankE - Math.Sin(_simTankHeadingRad) * tankRearHitch;
            double tankRearN = tankN - Math.Cos(_simTankHeadingRad) * tankRearHitch;

            double dImplE = tankRearE - prevImplE;
            double dImplN = tankRearN - prevImplN;
            if (dImplE * dImplE + dImplN * dImplN > 1e-12)
            {
                _simImplHeadingRad = ImplementJointGeometry.NormalizeAngle(Math.Atan2(dImplE, dImplN));
            }

            implAxleE = tankRearE - Math.Sin(_simImplHeadingRad) * implLength;
            implAxleN = tankRearN - Math.Cos(_simImplHeadingRad) * implLength;
        }
        else
        {
            double prevImplE = _simLastHitchE - Math.Sin(_simImplHeadingRad) * implLength;
            double prevImplN = _simLastHitchN - Math.Cos(_simImplHeadingRad) * implLength;

            double dE = hitchE - prevImplE;
            double dN = hitchN - prevImplN;
            if (dE * dE + dN * dN > 1e-12)
            {
                _simImplHeadingRad = ImplementJointGeometry.NormalizeAngle(Math.Atan2(dE, dN));
            }

            implAxleE = hitchE - Math.Sin(_simImplHeadingRad) * implLength;
            implAxleN = hitchN - Math.Cos(_simImplHeadingRad) * implLength;
        }

        _simLastHitchE = hitchE;
        _simLastHitchN = hitchN;

        double implGroundElev = tractorGroundElev;
        double implRollRad = 0.0;
        double implPitchRad = 0.0;
        if (_terrainSurface != null)
        {
            var iSlope = _terrainSurface.GetSlopeAt(implAxleE, implAxleN, _simImplHeadingRad);
            implGroundElev = iSlope.ElevationM;
            implRollRad = iSlope.CrossSlopeRad;
            implPitchRad = iSlope.GradeRad;
        }

        var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(
            _chainConfig, implAxleE, implAxleN, _simImplHeadingRad, implRollRad);
        double iAntElev = implGroundElev + _chainConfig.ImplementAntennaHeight * Math.Cos(implRollRad) * Math.Cos(implPitchRad);

        var simImplFix = new SimulatedReceiverFix(
            UtcEpochMs: tractorEpochMs,
            Easting: iAntE,
            Northing: iAntN,
            AltitudeM: iAntElev,
            GroundElevationM: implGroundElev,
            HeadingRad: _simImplHeadingRad,
            RollRad: implRollRad,
            PitchRad: implPitchRad,
            SpeedMs: speedMs,
            IsRtkFixed: true,
            RollSource: ImplementRollSource.Sensor);

        _estimator.UpdateImplementFix(simImplFix, null, _terrainSurface);
    }

    private bool TryEvaluatePreSolveSafetyFaultLocked(out string reason)
    {
        var linkage = _chainConfig.LinkageType;
        bool isJointed = linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;
        bool receiverConfigured = _implementReceiverService.ActiveSourceMode != ImplementReceiverSourceMode.Disabled ||
                                  _simImplActiveThisCycle;

        // 1. Jointed implements require an active implement receiver
        if (isJointed && !receiverConfigured)
        {
            reason = MissingImplementReceiverReason;
            return true;
        }

        // 2. Live tractor RTK Fixed is mandatory for passive implement steering
        //    (checked before reverse so a FixQuality=0 fix at (0,0) does not trigger false IsReverse)
        if (!_tractorRtkValidThisCycle)
        {
            reason = MissingTractorRtkReason;
            return true;
        }

        // 3. Live tractor roll correction must be valid
        if (!_tractorRollValidThisCycle)
        {
            reason = LostTractorRollReason;
            return true;
        }

        // 4. Reverse is not supported under passive implement steering
        if (_isReverseThisCycle)
        {
            reason = ReverseNotSupportedReason;
            return true;
        }

        var snap = _estimator.Current;

        // 5. Estimator roll / attitude fault (dedicated implement roll or tractor roll)
        if (snap.HealthStatus == EstimatorHealthStatus.RollSensorFault)
        {
            reason = snap.SafetyReason.StartsWith("Tractor", StringComparison.OrdinalIgnoreCase)
                ? LostTractorRollReason
                : LostDedicatedImplementRollReason;
            return true;
        }

        if (_engagedWithDedicatedImplementRoll &&
            isJointed &&
            snap.ActiveRollSource != ImplementRollSource.Sensor)
        {
            reason = LostDedicatedImplementRollReason;
            return true;
        }

        // 6. Estimator tractor RTK loss
        if (snap.HealthStatus == EstimatorHealthStatus.TractorFixOrRtkLost)
        {
            reason = MissingTractorRtkReason;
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
            reason = NormalizeDisengageReason(snap.SafetyReason, EstimatorUnhealthyReason);
            return true;
        }

        // 6. Hitch articulation (jackknife) guard
        if (isJointed)
        {
            double maxArtDeg = ResolveEffectiveMaxArticulationDeg(_configStore.Tool);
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

    private void RecordSafetyDisengageLocked(
        string reason,
        PassiveSteerGuidanceMode mode,
        double wpErrM = double.NaN,
        double tractorXteM = double.NaN)
    {
        reason = NormalizeDisengageReason(reason, EstimatorUnhealthyReason);
        var snap = _estimator.Current;
        double resolvedWpErr = double.IsFinite(wpErrM) ? wpErrM : _latestWorkingPointErrorM;
        double resolvedTrXte = double.IsFinite(tractorXteM) ? tractorXteM : _latestTractorCrossTrackM;
        double fixAgeSec = double.IsFinite(snap.ImplementFixAgeSec) ? snap.ImplementFixAgeSec : -1.0;

        _lastDisengageReason = reason;
        _disengageRing[_disengageHead] = new PassiveSteerDisengageEvent(
            UtcEpochMs: _lastTractorEpochMs,
            Mode: mode,
            Reason: reason,
            HealthStatus: snap.HealthStatus,
            RollSource: snap.ActiveRollSource,
            WorkingPointErrorM: resolvedWpErr,
            TractorCrossTrackM: resolvedTrXte,
            HitchJointAngleDeg: snap.HitchJointAngleDeg,
            SecondHitchJointAngleDeg: snap.SecondHitchJointAngleDeg,
            ImplementFixAgeSec: fixAgeSec);
        _disengageHead = (_disengageHead + 1) % DiagnosticRingCapacity;
        if (_disengageCountInRing < DiagnosticRingCapacity)
        {
            _disengageCountInRing++;
        }
        _totalDisengageCount++;

        if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "[PassiveImplementSteer] {Reason} (mode={Mode}, linkage={Linkage}, health={Health}, roll={Roll}, wpErr={WpErr:F3}m, tractorXte={TractorXte:F3}m, j1={J1:F1}deg, j2={J2:F1}deg, implFixAge={FixAge:F2}s)",
                reason,
                mode,
                _chainConfig.LinkageType,
                snap.HealthStatus,
                snap.ActiveRollSource,
                resolvedWpErr,
                resolvedTrXte,
                snap.HitchJointAngleDeg,
                snap.SecondHitchJointAngleDeg,
                fixAgeSec);
        }

        _lastCommandedSteerDeg = 0.0;
        _lastMpcSolveEpochMs = 0;
        _pendingFreshAcquisition = true;
        _lastSolvedTrack = null;
        _lastSolvedPassNumber = int.MinValue;
        _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
        _latestLeadInRefOffsetM = 0.0;
        ResetAcquisitionSafetyBoundsLocked();
        _mpcController.Reset();
        _cachedLinePreview?.UnlockTravelDirection();
        _cachedContourPreview?.UnlockTravelDirection();
        _wasContourModeLastSolve = false;
        _lastSolvedContourStripNum = -1;
        _turnTrackingInitialized = false;
        _lastSolvedRecordedGuide = null;
        _lastGuidanceMode = PassiveSteerGuidanceMode.None;
        _engagedWithDedicatedImplementRoll = false;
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
        if (data.UtcTimeOfDayMs >= 0)
        {
            if (!_hasTractorNmeaDayBase)
            {
                long initial = data.UtcEpochMs > 0
                    ? data.UtcEpochMs
                    : NmeaParserServiceFast.ComputeUtcEpochMs(data.UtcTimeOfDayMs);
                _tractorNmeaDayBaseEpochMs = initial - data.UtcTimeOfDayMs;
                _lastTractorNmeaTimeOfDayMs = data.UtcTimeOfDayMs;
                _hasTractorNmeaDayBase = true;
                epochMs = initial;
            }
            else
            {
                if (_lastTractorNmeaTimeOfDayMs - data.UtcTimeOfDayMs > 43_200_000)
                {
                    _tractorNmeaDayBaseEpochMs += 86_400_000L;
                }
                else if (data.UtcTimeOfDayMs - _lastTractorNmeaTimeOfDayMs > 43_200_000)
                {
                    _tractorNmeaDayBaseEpochMs -= 86_400_000L;
                }
                _lastTractorNmeaTimeOfDayMs = data.UtcTimeOfDayMs;
                epochMs = _tractorNmeaDayBaseEpochMs + data.UtcTimeOfDayMs;
            }
        }
        else if (data.UtcEpochMs > 0)
        {
            epochMs = data.UtcEpochMs;
        }
        else if (data.MotionTimestamp > 0)
        {
            if (!_hasMotionTimeAnchor || data.MotionTimestamp < _anchorMotionTicks)
            {
                _hasMotionTimeAnchor = true;
                _anchorMotionTicks = data.MotionTimestamp;
                _anchorMotionEpochMs = _lastTractorEpochMs > 0
                    ? _lastTractorEpochMs
                    : _anchorUtcEpochMs + (long)Math.Round(Stopwatch.GetElapsedTime(_anchorStopwatchTicks).TotalMilliseconds);
            }
            long deltaMs = (long)Math.Round((data.MotionTimestamp - _anchorMotionTicks) * 1000.0 / Stopwatch.Frequency);
            epochMs = _anchorMotionEpochMs + deltaMs;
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
                             desiredOptions.ExpectImplementReceiver != _estimatorOptions.ExpectImplementReceiver ||
                             Math.Abs(ResolveEffectiveMaxArticulationDeg(_configStore.Tool) - _configuredMaxArticulationDeg) > 1e-6;

        if (!configChanged && !profilePairChanged)
        {
            return;
        }

        int currentGpFitsBeforeSwap = _learner.TractorRearGpCandidate.FitCount + _learner.ImplementGpCandidate.FitCount;
        if ((_pairingDirty || currentGpFitsBeforeSwap != _lastPersistedGpFitCount) &&
            _learner.AcceptedWindows > 0 &&
            !string.IsNullOrWhiteSpace(_activeVehicleProfile) &&
            !string.IsNullOrWhiteSpace(_activeToolProfile))
        {
            _pendingEvictedPairing = _learner.SaveToProfile(
                _activeVehicleProfile,
                _activeToolProfile,
                _activeLoadedPairingProfile);
            _pairingDirty = false;
        }

        _chainConfig = desiredConfig;
        _estimatorOptions = desiredOptions;
        _configuredMaxArticulationDeg = ResolveEffectiveMaxArticulationDeg(_configStore.Tool);
        _estimator = new ImplementStateEstimator(_chainConfig, _estimatorOptions);
        _hasFedTractorFix = false;
        _simImplActiveThisCycle = false;
        _simImplInitialized = false;
        _hasTractorNmeaDayBase = false;
        _lastTractorNmeaTimeOfDayMs = -1;
        _hasMotionTimeAnchor = false;
        _learner = new RigSlipLearner(_chainConfig, _learnerOptionsOverride);
        Volatile.Write(ref _gpWorkerLearner, _learner);
        _mpcController = new ImplementLineMpcController(_chainConfig, BuildMpcOptions(_configStore));
        _cachedLinePreview = null;
        _cachedSourceTrack = null;
        _cachedTurnPathRef = null;
        _cachedTurnPreview = null;
        _turnTrackingInitialized = false;
        _cachedContourPreview = null;
        _cachedContourLineVersion = int.MinValue;
        _cachedContourStripNum = -1;
        _cachedContourPointCount = 0;
        _lastSolvedContourStripNum = -1;
        _wasContourModeLastSolve = false;
        _cachedRecordedGuideRef = null;
        _cachedRecordedAdapter = null;
        _lastSolvedRecordedGuide = null;
        _recordedProgressSegHint = 0;
        _lastGuidanceMode = PassiveSteerGuidanceMode.None;
        _lastObservedRollSource = ImplementRollSource.None;
        _lastMpcSolveEpochMs = 0;
        _lastCommandedSteerDeg = 0.0;
        _pendingFreshAcquisition = true;
        _lastSolvedTrack = null;
        _lastSolvedPassNumber = int.MinValue;
        _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
        _latestLeadInRefOffsetM = 0.0;
        ResetAcquisitionSafetyBoundsLocked();
        _borrowedRollWarnedThisSession = false;
        _engagedWithDedicatedImplementRoll = false;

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

        _activeLoadedPairingProfile = profile;
        _learner.LoadFromProfile(profile, _estimator, _mpcController);
        _lastObservedAcceptedWindows = _learner.AcceptedWindows;
        _lastPersistedAcceptedWindows = _learner.AcceptedWindows;
        _lastPersistedGpFitCount = _learner.TractorRearGpCandidate.FitCount + _learner.ImplementGpCandidate.FitCount;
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
        var c = store.Connections;
        var linkage = ImplementLinkageTypeResolver.FromToolConfig(t);

        double implHitchLen = Math.Max(0.1, Math.Abs(t.TrailingHitchLength));
        double tankHitchLen = Math.Max(0.1, Math.Abs(t.TankTrailingHitchLength));
        double tankRearHitch = Math.Max(0.0, t.TankRearHitchLength);
        double implAntBehindAxle = t.ImplementAntennaBehindAxle;
        double implAntOffset = t.ImplementAntennaOffset;
        double implAntHeight = Math.Max(0.0, t.ImplementAntennaHeight);

        if (c.ImplementSteerEnabled)
        {
            implAntHeight = Math.Max(0.0, c.ImplementGpsAntennaHeight);
            implAntOffset = c.ImplementGpsAntennaRight;
            if (linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
            {
                implAntBehindAxle = c.ImplementGpsAntennaBehindHitch - implHitchLen;
            }
            if (linkage == ImplementLinkageType.TowBetweenTractor && tankRearHitch <= 0.0)
            {
                tankRearHitch = tankHitchLen;
            }
        }

        double tractorHitch = linkage switch
        {
            ImplementLinkageType.RearMounted => Math.Max(0.0, v.ThreePointHitchLength + t.WorkingPointFromHitch),
            ImplementLinkageType.FrontMounted => Math.Max(0.0, v.ThreePointHitchLength),
            _ => Math.Max(0.0, double.IsFinite(v.HitchLength) ? v.HitchLength : 1.5)
        };

        double frontHitch = linkage == ImplementLinkageType.FrontMounted
            ? Math.Max(0.0, v.FrontHitchLength + t.WorkingPointFromHitch)
            : Math.Max(0.0, v.FrontHitchLength);

        double steerRateDegS = double.IsFinite(store.AutoSteer.WheelSpeedDegS) && store.AutoSteer.WheelSpeedDegS > 0
            ? Math.Clamp(store.AutoSteer.WheelSpeedDegS, 10.0, 75.0)
            : (store.Simulator.Enabled ? GpsSimulationService.WheelSpeed(0) : 45.0);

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
            SteerRateLimitDegS = steerRateDegS,
            ImplementHitchLength = implHitchLen,
            ToolToPivot = t.TrailingToolToPivotLength,
            ImplementOffset = t.Offset,
            WorkingWidth = Math.Max(0.5, store.ActualToolWidth),
            ImplementAntennaBehindAxle = implAntBehindAxle,
            ImplementAntennaOffset = implAntOffset,
            ImplementAntennaHeight = implAntHeight,
            TankHitchLength = tankHitchLen,
            TankRearHitch = tankRearHitch
        };
    }

    private static ImplementEstimatorOptions BuildEstimatorOptions(
        ConfigurationStore store,
        ImplementLinkageType linkage,
        ImplementReceiverSourceMode receiverSource)
    {
        bool isJointed = linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;

        // Jointed tools ALWAYS require the implement receiver; mounted tools treat it as optional.
        bool? expectImplRx = isJointed
            ? true
            : (receiverSource == ImplementReceiverSourceMode.Disabled ? false : null);

        return new ImplementEstimatorOptions
        {
            ExpectImplementReceiver = expectImplRx,
            MaxImplementFixDropoutSec = 0.30,
            MaxTractorFixDropoutSec = 0.30
        };
    }

    private static double ResolveEffectiveMaxArticulationDeg(ToolConfig tool)
    {
        if (tool.TrailingMaxAngle > 0.0 && double.IsFinite(tool.TrailingMaxAngle))
        {
            return Math.Clamp(tool.TrailingMaxAngle, 15.0, 85.0);
        }
        return Math.Clamp(tool.MaxArticulationAngleDeg, 15.0, 85.0);
    }

    private static ImplementMpcOptions BuildMpcOptions(ConfigurationStore store) =>
        new()
        {
            MaxHitchArticulationDeg = ResolveEffectiveMaxArticulationDeg(store.Tool)
        };

    private PassiveImplementSteerTelemetry BuildTelemetryLocked()
    {
        bool enabled = IsPassiveSteerActive;
        var snap = _estimator.Current;
        var learn = _learner.Current;
        var linkage = _chainConfig.LinkageType;
        bool isJointed = linkage is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;

        var rxMode = _implementReceiverService.ActiveSourceMode;
        int rxPort = _implementReceiverService.ActivePort;
        bool rxConnected = _implementReceiverService.IsConnected || _simImplActiveThisCycle;
        double rxRateHz = _implementReceiverService.IsConnected
            ? _implementReceiverService.Sentences.GetRateHz()
            : (_simImplActiveThisCycle ? 30.0 : 0.0);
        int implFixQuality = rxConnected ? _latestImplFixQuality : 0;

        bool borrowedRollWarning = enabled &&
                                   isJointed &&
                                   (snap.ActiveRollSource == ImplementRollSource.BorrowedFromTractor ||
                                    snap.OperatorWarningRequired);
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
            LastDisengageReason: _lastDisengageReason,
            AcquisitionPhase: _latestAcquisitionPhase,
            LeadInReferenceOffsetM: _latestLeadInRefOffsetM);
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
        FlushEvictedPairingIfAny();
    }

    private void OnRigGeometryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _rigConfigDirty = true;
        lock (_syncLock)
        {
            EnsureRigConfiguredLocked();
            PublishLocked();
        }
        FlushEvictedPairingIfAny();
    }

    private void OnRigControlPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AutoSteerConfig.WheelSpeedDegS)
            or nameof(SimulatorConfig.Enabled))
        {
            _rigConfigDirty = true;
            lock (_syncLock)
            {
                EnsureRigConfiguredLocked();
                PublishLocked();
            }
            FlushEvictedPairingIfAny();
        }
    }

    private void OnConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionConfig.ImplementReceiverSource)
            or nameof(ConnectionConfig.ImplementReceiverPort))
        {
            _rigConfigDirty = true;
            lock (_syncLock)
            {
                EnsureRigConfiguredLocked();
                PublishLocked();
            }
            FlushEvictedPairingIfAny();
        }
        else if (e.PropertyName == nameof(ConnectionConfig.ImplementSteerEnabled))
        {
            lock (_syncLock)
            {
                if (!IsPassiveSteerActive)
                {
                    _engagedWithDedicatedImplementRoll = false;
                }
                PublishLocked();
            }
        }
    }

    private void FlushEvictedPairingIfAny()
    {
        ImplementPairingProfile? evicted;
        lock (_syncLock)
        {
            evicted = _pendingEvictedPairing;
            _pendingEvictedPairing = null;
        }
        if (evicted != null)
        {
            try
            {
                _configService.PairingProfiles.Save(evicted);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[PassiveImplementSteer] Failed to save evicted pairing profile: {Message}", ex.Message);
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
        _hasFedTractorFix = false;
        _simImplActiveThisCycle = false;
        _simImplInitialized = false;
        _learner.ResetWindow();
        _mpcController.Reset();
        _implementReceiverService.Reset();
        _lastConsumedImplSequence = 0;
        _latestImplFixQuality = 0;
        _lastCommandedSteerDeg = 0.0;
        _lastMpcSolveEpochMs = 0;
        _lastTractorEpochMs = 0;
        _hasTractorNmeaDayBase = false;
        _lastTractorNmeaTimeOfDayMs = -1;
        _hasMotionTimeAnchor = false;
        _latestWorkingPointErrorM = 0.0;
        _latestTractorCrossTrackM = 0.0;
        _pendingFreshAcquisition = true;
        _lastSolvedTrack = null;
        _lastSolvedPassNumber = int.MinValue;
        _latestAcquisitionPhase = PassAcquisitionPhase.OnPass;
        _latestLeadInRefOffsetM = 0.0;
        ResetAcquisitionSafetyBoundsLocked();
        _wasInYouTurnLastCycle = false;
        _cachedContourPreview = null;
        _cachedContourLineVersion = int.MinValue;
        _cachedContourStripNum = -1;
        _cachedContourPointCount = 0;
        _lastSolvedContourStripNum = -1;
        _wasContourModeLastSolve = false;
        _cachedRecordedGuideRef = null;
        _cachedRecordedAdapter = null;
        _lastSolvedRecordedGuide = null;
        _recordedProgressSegHint = 0;
        _lastGuidanceMode = PassiveSteerGuidanceMode.None;
        _borrowedRollWarnedThisSession = false;
        _engagedWithDedicatedImplementRoll = false;
        _lastDisengageReason = string.Empty;
        ResetDiagnosticSessionLocked();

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
            int currentGpFits = _learner.TractorRearGpCandidate.FitCount + _learner.ImplementGpCandidate.FitCount;
            if ((_pairingDirty || currentGpFits != _lastPersistedGpFitCount) && _learner.AcceptedWindows > 0)
            {
                profileToSave = _learner.SaveToProfile(
                    _activeVehicleProfile,
                    _activeToolProfile,
                    _activeLoadedPairingProfile);
                _activeLoadedPairingProfile = profileToSave;
                if (string.Equals(_activeVehicleProfile, _configStore.ActiveVehicleProfileName ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(_activeToolProfile, _configStore.ActiveToolProfileName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    _configStore.ActiveImplementPairingProfile = profileToSave;
                }
                _lastPersistedAcceptedWindows = _learner.AcceptedWindows;
                _lastPersistedGpFitCount = currentGpFits;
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

    public int CopyPredictedWorkingPath(Span<float> east, Span<float> north)
    {
        lock (_syncLock)
        {
            return _mpcController.CopyPredictedWorkingPath(east, north);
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
        _configStore.AutoSteer.PropertyChanged -= OnRigControlPropertyChanged;
        _configStore.Simulator.PropertyChanged -= OnRigControlPropertyChanged;
        _configStore.Connections.PropertyChanged -= OnConnectionPropertyChanged;
        _fieldService.ActiveFieldChanged -= OnActiveFieldChanged;

        Stop();
        _gpBackgroundWorker.Dispose();
    }
}
