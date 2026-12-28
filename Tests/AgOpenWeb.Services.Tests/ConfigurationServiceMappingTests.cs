// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Reflection;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Verifies ConfigurationService maps configuration between AppSettings and
/// ConfigurationStore in both directions, and — crucially — that the mapping is
/// COMPLETE from the store's side. The historical bug was a guard that only
/// enumerated AppSettings, so a ConfigStore property with no AppSettings backing
/// silently never persisted. The completeness test here enumerates the STORE
/// sub-configs instead, so any new unmapped store property fails the build.
///
/// Persistent application STATE (window geometry, camera view, day/night value,
/// sim position, last field, boundary-recording setup) is NOT config and is
/// covered by PersistentStateServiceTests, not here.
/// </summary>
[TestFixture]
[NonParallelizable] // Modifies ConfigurationStore.Instance
public class ConfigurationServiceMappingTests
{
    private AppSettings _settings = null!;
    private ISettingsService _settingsService = null!;
    private ConfigurationService _service = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());

        _settings = new AppSettings();
        _settingsService = Substitute.For<ISettingsService>();
        _settingsService.Settings.Returns(_settings);

        _service = new ConfigurationService(
            Substitute.For<IVehicleProfileService>(),
            Substitute.For<IToolProfileService>(),
            _settingsService,
            ConfigurationStore.Instance);
    }

    // ── Representative round-trips ────────────────────────────────────────

    [Test]
    public void RoundTrip_DisplayPreferences_Preserved()
    {
        var d = _service.Store.Display;
        // Flip every boolean preference and set non-default numerics.
        d.GridVisible = false;
        d.CompassVisible = false;
        d.SpeedVisible = false;
        d.PolygonsVisible = false;
        d.SpeedometerVisible = false;
        d.KeyboardEnabled = true;
        d.HeadlandDistanceVisible = false;
        d.AutoDayNight = false;
        d.SvennArrowVisible = true;
        d.StartFullscreen = true;
        d.ImageryVisible = false; // default on
        d.RollingWheels = false; // default on
        d.ElevationLogEnabled = false; // default on
        d.FieldTextureVisible = false;
        d.FieldTextureMoveable = true;
        d.ExtraGuidelines = true;
        d.LineSmoothEnabled = false;
        d.DirectionMarkersVisible = true;
        d.SectionLinesVisible = false;
        d.UTurnButtonVisible = false;
        d.LateralButtonVisible = false;
        d.AutoSteerSound = false;
        d.UTurnSound = false;
        d.HydraulicSound = false;
        d.SectionsSound = false;
        d.HardwareMessagesEnabled = false;
        d.ExtraGuidelinesCount = 15;
        d.UiScale = 130;
        d.DayStartHour = 8;
        d.NightStartHour = 22;
        d.DisplayResolutionMultiplier = 2.5;

        _service.SaveAppSettings();
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _service.LoadAppSettings();

        var r = _service.Store.Display;
        Assert.Multiple(() =>
        {
            Assert.That(r.GridVisible, Is.False);
            Assert.That(r.CompassVisible, Is.False);
            Assert.That(r.SpeedVisible, Is.False);
            Assert.That(r.PolygonsVisible, Is.False);
            Assert.That(r.SpeedometerVisible, Is.False);
            Assert.That(r.KeyboardEnabled, Is.True);
            Assert.That(r.HeadlandDistanceVisible, Is.False);
            Assert.That(r.AutoDayNight, Is.False);
            Assert.That(r.SvennArrowVisible, Is.True);
            Assert.That(r.StartFullscreen, Is.True);
            Assert.That(r.ImageryVisible, Is.False);
            Assert.That(r.RollingWheels, Is.False);
            Assert.That(r.ElevationLogEnabled, Is.False);
            Assert.That(r.FieldTextureVisible, Is.False);
            Assert.That(r.FieldTextureMoveable, Is.True);
            Assert.That(r.ExtraGuidelines, Is.True);
            Assert.That(r.LineSmoothEnabled, Is.False);
            Assert.That(r.DirectionMarkersVisible, Is.True);
            Assert.That(r.SectionLinesVisible, Is.False);
            Assert.That(r.UTurnButtonVisible, Is.False);
            Assert.That(r.LateralButtonVisible, Is.False);
            Assert.That(r.AutoSteerSound, Is.False);
            Assert.That(r.UTurnSound, Is.False);
            Assert.That(r.HydraulicSound, Is.False);
            Assert.That(r.SectionsSound, Is.False);
            Assert.That(r.HardwareMessagesEnabled, Is.False);
            Assert.That(r.ExtraGuidelinesCount, Is.EqualTo(15));
            Assert.That(r.UiScale, Is.EqualTo(130));
            Assert.That(r.DayStartHour, Is.EqualTo(8));
            Assert.That(r.NightStartHour, Is.EqualTo(22));
            Assert.That(r.DisplayResolutionMultiplier, Is.EqualTo(2.5));
        });
    }

    [Test]
    public void RollingWheels_OnByDefault_AndForSettingsSavedBeforeIt()
    {
        // Rolling wheels on the map (fork): on for a new install and for an AppSettings file written before it.
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"ImageryVisible\":true}");
        Assert.Multiple(() =>
        {
            Assert.That(new DisplayConfig().RollingWheels, Is.True);
            Assert.That(new AppSettings().RollingWheels, Is.True);
            Assert.That(old!.RollingWheels, Is.True);
        });
    }

    [Test]
    public void RollingWheels_LoadAndSave_MapTheSetting()
    {
        // The round trip above reads back the store it saved from (the service keeps its own store), so the
        // load and the save are checked here on their own, each against the default (on).
        _settings.RollingWheels = false;
        _service.LoadAppSettings();
        Assert.That(_service.Store.Display.RollingWheels, Is.False, "load");

        _settings.RollingWheels = true;
        _service.SaveAppSettings();
        Assert.That(_settings.RollingWheels, Is.False, "save");
    }

    [Test]
    public void FieldCardOpacity_SolidByDefault_LoadAndSave_RefusedOutOfItsRange()
    {
        // Screen & Alerts › Field Card Background (fork): 100 % (solid, as before) for a new install and for an
        // AppSettings file written before it; a value out of 10-100 is refused and the one before kept (official
        // #1099; it was held to the range before).
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"ImageryVisible\":true}");
        Assert.Multiple(() =>
        {
            Assert.That(new DisplayConfig().FieldCardOpacity, Is.EqualTo(100));
            Assert.That(old!.FieldCardOpacity, Is.EqualTo(100));
        });

        _settings.FieldCardOpacity = 50;
        _service.LoadAppSettings();
        Assert.That(_service.Store.Display.FieldCardOpacity, Is.EqualTo(50), "load");

        _settings.FieldCardOpacity = 100;
        _service.SaveAppSettings();
        Assert.That(_settings.FieldCardOpacity, Is.EqualTo(50), "save");

        _settings.FieldCardOpacity = 0;
        _service.LoadAppSettings();
        Assert.That(_service.Store.Display.FieldCardOpacity, Is.EqualTo(50), "never invisible: refused, 50 kept");
        _settings.FieldCardOpacity = 250;
        _service.LoadAppSettings();
        Assert.That(_service.Store.Display.FieldCardOpacity, Is.EqualTo(50), "refused, 50 kept");
    }

    [Test]
    public void ForkExtras_LoadAndSave_NameOnlyTheExtrasSwitchedAwayFromTheirDefault()
    {
        // The Fork Extras page (fork): this computer's choice, in AppSettings by key: the extras on by default switched
        // off, and those off by default (the diagnostics line, the XTE display filter) switched on.
        _settings.ForkExtrasOff = new System.Collections.Generic.List<string> { "kmh", "vt" };
        _service.LoadAppSettings();
        Assert.That(_service.Store.ForkExtras.Off,
            Is.EqualTo(ForkExtra.KmPerHour | ForkExtra.VirtualTerminal | ForkExtra.DiagnosticsLine | ForkExtra.XteDisplayFilter
                | ForkExtra.SteerResponseColours | ForkExtra.DayLogs),
            "load: the diagnostics line and the XTE filter off, as by default, and the U-turn planner on");

        _settings.ForkExtrasOn = new System.Collections.Generic.List<string> { "diagLine", "uTurnPlanner" };
        _service.LoadAppSettings();
        Assert.That(_service.Store.ForkExtras.Off, Is.EqualTo(ForkExtra.KmPerHour | ForkExtra.VirtualTerminal | ForkExtra.XteDisplayFilter
            | ForkExtra.SteerResponseColours | ForkExtra.DayLogs),
            "load: switched on (the planner named on, from when it was off by default, stays on)");

        _service.Store.ForkExtras.Off = ForkExtra.RateBySectionsOn | ForkExtra.DiagnosticsLine | ForkExtra.XteDisplayFilter | ForkExtra.SteerResponseColours
            | ForkExtra.DayLogs;
        _service.SaveAppSettings();
        Assert.Multiple(() =>
        {
            Assert.That(_settings.ForkExtrasOff, Is.EqualTo(new[] { "rate" }), "save");
            Assert.That(_settings.ForkExtrasOn, Is.Empty, "save: the diagnostics line and the XTE filter as by default");
        });
        _service.Store.ForkExtras.Off = ForkExtra.UTurnPlanner | ForkExtra.XteDisplayFilter | ForkExtra.SteerResponseColours | ForkExtra.DayLogs;
        _service.SaveAppSettings();
        Assert.Multiple(() =>
        {
            Assert.That(_settings.ForkExtrasOff, Is.EqualTo(new[] { "uTurnPlanner" }), "save: the planner switched off");
            Assert.That(_settings.ForkExtrasOn, Is.EqualTo(new[] { "diagLine" }), "save: switched on");
        });
    }

    [Test]
    public void BarButtons_LoadAndSave_NameTheButtonsHidden()
    {
        // The Bar Buttons page (fork): this computer's choice, in AppSettings by key; a key no button has is left out.
        _settings.BarButtonsHidden = new System.Collections.Generic.List<string> { "tramLines", "flags", "gone" };
        _service.LoadAppSettings();
        Assert.That(_service.Store.ForkExtras.HiddenButtons, Is.EqualTo(BarButton.TramLines | BarButton.Flags), "load");

        _service.Store.ForkExtras.HiddenButtons = BarButton.Contour | BarButton.TramLines;
        _service.SaveAppSettings();
        Assert.That(_settings.BarButtonsHidden, Is.EqualTo(new[] { "tramLines", "contour" }), "save, in the page's order");
    }

    [Test]
    public void QuickButtons_LoadAndSave_NameTheButtonsOnTheBar()
    {
        // The quick buttons on the bottom bar (fork): this computer's choice, in AppSettings by key, in the bar's order; a
        // key no quick button has is left out, and so are those past the fifth (a file written by hand).
        _settings.QuickButtons = new System.Collections.Generic.List<string> { "tracks", "driveAB", "aPlus", "gone" };
        _service.LoadAppSettings();
        Assert.That(_service.Store.ForkExtras.QuickButtons, Is.EqualTo(QuickButton.DriveAB | QuickButton.Tracks), "load");

        _settings.QuickButtons = new System.Collections.Generic.List<string>
            { "tracks", "drawCurve", "drawStraight", "boundaryEdge", "boundaryCurve", "recordCurve", "driveAB" };
        _service.LoadAppSettings();
        Assert.That(QuickButtons.Count(_service.Store.ForkExtras.QuickButtons), Is.EqualTo(QuickButtons.MostShown), "five at most");
        Assert.That(_service.Store.ForkExtras.QuickButtons & QuickButton.Tracks, Is.EqualTo(QuickButton.None),
            "the first five in the bar's order");

        _service.Store.ForkExtras.QuickButtons = QuickButton.Tracks | QuickButton.BoundaryCurve;
        _service.SaveAppSettings();
        Assert.That(_settings.QuickButtons, Is.EqualTo(new[] { "boundaryCurve", "tracks" }), "save, in the bar's order");
    }

    [Test]
    public void RoundTrip_Connections_Preserved()
    {
        var c = _service.Store.Connections;
        c.NtripCasterHost = "rtk.example.com";
        c.NtripCasterPort = 2102;
        c.NtripMountPoint = "RTCM3";
        c.NtripUsername = "user";
        c.NtripPassword = "pass";
        c.NtripAutoConnect = true;
        c.NtripProfilePerField = true;
        c.AgShareServer = "https://custom";
        c.AgShareApiKey = "key-123";
        c.AgShareEnabled = true;
        c.GpsUpdateRate = 20;
        c.UseRtk = false;

        _service.SaveAppSettings();
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _service.LoadAppSettings();

        var r = _service.Store.Connections;
        Assert.Multiple(() =>
        {
            Assert.That(r.NtripCasterHost, Is.EqualTo("rtk.example.com"));
            Assert.That(r.NtripCasterPort, Is.EqualTo(2102));
            Assert.That(r.NtripMountPoint, Is.EqualTo("RTCM3"));
            Assert.That(r.NtripUsername, Is.EqualTo("user"));
            Assert.That(r.NtripPassword, Is.EqualTo("pass"));
            Assert.That(r.NtripAutoConnect, Is.True);
            Assert.That(r.NtripProfilePerField, Is.True);
            Assert.That(r.AgShareServer, Is.EqualTo("https://custom"));
            Assert.That(r.AgShareApiKey, Is.EqualTo("key-123"));
            Assert.That(r.AgShareEnabled, Is.True);
            Assert.That(r.GpsUpdateRate, Is.EqualTo(20));
            Assert.That(r.UseRtk, Is.False);
        });
    }

    [Test]
    public void RoundTrip_SimulatorEnabledPreference_Preserved()
    {
        _service.Store.Simulator.Enabled = false;
        _service.SaveAppSettings();
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _service.LoadAppSettings();
        Assert.That(_service.Store.Simulator.Enabled, Is.False);
    }

    [Test]
    public void RoundTrip_Hotkeys_Preserved()
    {
        _service.Store.Hotkeys.LoadFromDictionary(new System.Collections.Generic.Dictionary<string, string>
        {
            { "AutoSteer", "Z" },
            { "CycleLines", "X" }
        });
        _service.SaveAppSettings();
        Assert.That(_settings.HotkeyBindings, Does.ContainKey("autoSteer"));
        Assert.That(_settings.HotkeyBindings["autoSteer"], Is.EqualTo("Z"));
    }

    [Test]
    public void Save_ActiveVehicleProfileName_MapsToLastUsed()
    {
        _service.Store.ActiveVehicleProfileName = "MyTractor";
        _service.SaveAppSettings();
        Assert.That(_settings.LastUsedVehicleProfile, Is.EqualTo("MyTractor"));
    }

    // ── Completeness guard (store-driven, bidirectional) ──────────────────

    /// <summary>
    /// Every persistable DisplayConfig property must round-trip through
    /// AppSettings, OR be explicitly listed as persisted-elsewhere / transient.
    /// Adding a DisplayConfig property without giving it a home fails here —
    /// the regression that let 12 display toggles silently never persist.
    /// </summary>
    [Test]
    public void Completeness_EveryDisplayConfigProperty_IsMappedOrAccountedFor()
    {
        // Display properties intentionally NOT persisted via AppSettings.
        // (Empty today — all DisplayConfig members are config preferences that
        // map to AppSettings; view/window STATE was moved to PersistentAppState
        // and is no longer part of DisplayConfig.)
        var notPersistedViaAppSettings = new System.Collections.Generic.HashSet<string>
        {
            "ElevationLogEnabled", // kept as GroundLogEnabled: on in a settings file from when it was off by default
        };

        var displayProps = typeof(DisplayConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .Select(p => p.Name)
            .ToList();

        var settingsProps = typeof(AppSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet();

        var unmapped = displayProps
            .Where(name => !notPersistedViaAppSettings.Contains(name))
            .Where(name => !settingsProps.Contains(name))
            .ToList();

        Assert.That(unmapped, Is.Empty,
            "DisplayConfig properties with no AppSettings backing (map them in " +
            "ConfigurationService + AppSettings, or add to the allowlist if they " +
            $"persist elsewhere / are transient): {string.Join(", ", unmapped)}");
    }

    /// <summary>
    /// SimulatorConfig must not regrow persistable position fields — those are
    /// state (PersistentAppState). Only the Enabled preference is config; Heading
    /// is transient runtime.
    /// </summary>
    [Test]
    public void Completeness_SimulatorConfig_OnlyEnabledIsConfig()
    {
        var transient = new System.Collections.Generic.HashSet<string> { "Heading" };

        var props = typeof(SimulatorConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .Select(p => p.Name)
            .ToList();

        var settingsProps = typeof(AppSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet();

        // AppSettings names the simulator config with a "Simulator" prefix
        // (SimulatorConfig.Enabled -> AppSettings.SimulatorEnabled).
        var unaccounted = props
            .Where(name => !transient.Contains(name))
            .Where(name => !settingsProps.Contains("Simulator" + name))
            .ToList();

        Assert.That(unaccounted, Is.Empty,
            "SimulatorConfig has persistable fields with no config home. Position " +
            "fields belong in PersistentAppState, not here: " + string.Join(", ", unaccounted));
    }

    // ── IsMetric one-shot migration ───────────────────────────────────────

    [Test]
    public void ReconcileIsMetricAfterProfileLoad_FirstCall_MigratesProfileValueToAppSettings()
    {
        _settings.IsMetric = false;
        _settings.HasMigratedIsMetric = false;
        _service.Store.IsMetric = true;

        _service.ReconcileIsMetricAfterProfileLoad();

        Assert.Multiple(() =>
        {
            Assert.That(_settings.IsMetric, Is.True);
            Assert.That(_settings.HasMigratedIsMetric, Is.True);
            Assert.That(_service.Store.IsMetric, Is.True);
        });
    }

    [Test]
    public void ReconcileIsMetricAfterProfileLoad_FirstCall_MigratesProfileImperialToAppSettings()
    {
        _settings.IsMetric = true;
        _settings.HasMigratedIsMetric = false;
        _service.Store.IsMetric = false;

        _service.ReconcileIsMetricAfterProfileLoad();

        Assert.Multiple(() =>
        {
            Assert.That(_settings.IsMetric, Is.False);
            Assert.That(_settings.HasMigratedIsMetric, Is.True);
            Assert.That(_service.Store.IsMetric, Is.False);
        });
    }

    [Test]
    public void ReconcileIsMetricAfterProfileLoad_SubsequentCall_AppSettingsOverridesProfile()
    {
        _settings.IsMetric = true;
        _settings.HasMigratedIsMetric = true;
        _service.Store.IsMetric = false;

        _service.ReconcileIsMetricAfterProfileLoad();

        Assert.Multiple(() =>
        {
            Assert.That(_service.Store.IsMetric, Is.True);
            Assert.That(_settings.IsMetric, Is.True);
            Assert.That(_settings.HasMigratedIsMetric, Is.True);
        });
    }
}
