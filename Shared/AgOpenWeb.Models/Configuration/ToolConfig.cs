// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// Tool/implement configuration.
/// Consolidates tool-related settings from ToolConfiguration.
/// </summary>
public class ToolConfig : SettingsObject
{
    /// <summary>
    /// Maximum number of sections supported across the app. Section on/off
    /// for sections 1–16 ships in PGN 239/254; sections 17–64 ship in the
    /// 64-section PGN 229 (sent only when more than 16 sections are configured).
    /// </summary>
    public const int MaxSections = 64;

    // Tool dimensions
    private double _width = 6.0;
    public double Width
    {
        get => _width;
        set
        {
            if (Set(ref _width, value))
                OnPropertyChanged(nameof(HalfWidth));
        }
    }

    public double HalfWidth => Width / 2.0;

    private double _overlap;
    public double Overlap
    {
        get => _overlap;
        set => Set(ref _overlap, value);
    }

    private double _offset;
    public double Offset
    {
        get => _offset;
        set => Set(ref _offset, value);
    }

    // Rigid (front/rear fixed) tool: its working point (e.g. a tiller's rotor, a boom) from the
    // tractor hitch it is mounted on (the rear 3-point's lower links, or the front 3-point), measured
    // away from the tractor: behind a rear hitch, ahead of a front one. Negative = the working point
    // is on the tractor's side of the hitch. The tractor's hitch is the vehicle's
    // (Vehicle.ThreePointHitchLength / FrontHitchLength), so one tool profile fits every tractor
    // (#547; ISO 11783-10: the device element's offset from its connector). Trailing/TBT tools hang
    // on the drawbar (Vehicle.HitchLength) and use their own lengths below.
    private double _workingPointFromHitch;
    public double WorkingPointFromHitch
    {
        get => _workingPointFromHitch;
        set => Set(ref _workingPointFromHitch, value);
    }

    // Fore-aft length of the implement body, from its attachment (hitch for rigid
    // tools, tool pivot for trailing) to the rearmost point. Used by the hard-
    // boundary U-turn clearance check so a long mounted implement's rear corners
    // don't swing into a fence. 0 = unspecified (clearance falls back to the
    // working-width line only).
    private double _length;
    public double Length
    {
        get => _length;
        set => Set(ref _length, value);
    }

    // Distance from hitch to trailing tool, measured behind the hitch.
    // Convention: positive = tool is behind hitch (the only physically valid direction
    // for a trailing implement). Sign-agnostic at runtime; legacy profiles with
    // negative values are migrated on load.
    private double _trailingHitchLength = 2.5;
    public double TrailingHitchLength
    {
        get => _trailingHitchLength;
        set => Set(ref _trailingHitchLength, value);
    }

    private double _tankTrailingHitchLength = 3.0;
    public double TankTrailingHitchLength
    {
        get => _tankTrailingHitchLength;
        set => Set(ref _tankTrailingHitchLength, value);
    }

    private double _trailingToolToPivotLength;
    /// <summary>Trailing / TBT: the tool's working centre from its wheels (the pivot), AgOpenGPS's
    /// setTool_trailingToolToPivotLength: positive behind them, negative ahead (the Tool panel's
    /// Behind / Ahead).</summary>
    public double TrailingToolToPivotLength
    {
        get => _trailingToolToPivotLength;
        set => Set(ref _trailingToolToPivotLength, value);
    }

    // ISO 11783 hitch/coupling type code (-1 = not available, 0 = unknown/default,
    // 1..10 = specific ISO coupling standards). Stored as the ISO integer; the UI
    // shows the text description. Informational metadata for now (export/PGN).
    private int _hitchType;
    public int HitchType
    {
        get => _hitchType;
        set => Set(ref _hitchType, value);
    }

    // Tool type flags
    private bool _isToolTrailing;
    public bool IsToolTrailing
    {
        get => _isToolTrailing;
        set => SetProperty(ref _isToolTrailing, value);
    }

    private bool _isToolTBT;
    public bool IsToolTBT
    {
        get => _isToolTBT;
        set => SetProperty(ref _isToolTBT, value);
    }

    private bool _isToolRearFixed = true;
    public bool IsToolRearFixed
    {
        get => _isToolRearFixed;
        set => SetProperty(ref _isToolRearFixed, value);
    }

    private bool _isToolFrontFixed;
    public bool IsToolFrontFixed
    {
        get => _isToolFrontFixed;
        set => SetProperty(ref _isToolFrontFixed, value);
    }

    // Section look-ahead, s: how long before an edge the module is asked to switch, to cover
    // the valves' own time (the map waits that long, so it paints where product lands, #707).
    // AgOpenGPS's defaults (ToolSettings setVehicle_toolLookAheadOn 1.0, ...Off 0.5): on 0 a
    // sprayer with real valves started 2.5 m late at 9 km/h and ran on into the headland, and
    // the map showed ground as sprayed before any product reached it (field job harness C16).
    public const double DefaultLookAheadOn = 1.0;
    public const double DefaultLookAheadOff = 0.5;
    private double _lookAheadOnSetting = DefaultLookAheadOn;
    public double LookAheadOnSetting
    {
        get => _lookAheadOnSetting;
        set => Set(ref _lookAheadOnSetting, value);
    }

    private double _lookAheadOffSetting = DefaultLookAheadOff;
    public double LookAheadOffSetting
    {
        get => _lookAheadOffSetting;
        set => Set(ref _lookAheadOffSetting, value);
    }

    private double _turnOffDelay;
    public double TurnOffDelay
    {
        get => _turnOffDelay;
        set => Set(ref _turnOffDelay, value);
    }

    // Section configuration
    private int _minCoverage;
    public int MinCoverage
    {
        get => _minCoverage;
        set => Set(ref _minCoverage, value);
    }

    private bool _isMultiColoredSections;
    public bool IsMultiColoredSections
    {
        get => _isMultiColoredSections;
        set => SetProperty(ref _isMultiColoredSections, value);
    }

    // Section colors (RGB values stored as 0xRRGGBB)
    // Default colors match AgOpenGPS preset palette (16 hues, cycled across all
    // MaxSections so sections 17–64 also get a sensible default color).
    private static readonly uint[] DefaultSectionPalette =
    {
        0x00FF00, // Green
        0xFF0000, // Red
        0x0000FF, // Blue
        0xFFFF00, // Yellow
        0xFF00FF, // Magenta
        0x00FFFF, // Cyan
        0xFF8000, // Orange
        0x8000FF, // Purple
        0x80FF00, // Lime
        0xFF0080, // Pink
        0x0080FF, // Sky Blue
        0x80FF80, // Light Green
        0xFF8080, // Light Red
        0x8080FF, // Light Blue
        0xFFFF80, // Light Yellow
        0xFF80FF  // Light Magenta
    };

    private uint[] _sectionColors = CreateDefaultSectionColors();

    private static uint[] CreateDefaultSectionColors()
    {
        var colors = new uint[MaxSections];
        for (int i = 0; i < MaxSections; i++)
            colors[i] = DefaultSectionPalette[i % DefaultSectionPalette.Length];
        return colors;
    }

    /// <summary>
    /// Section colors as RGB values (0xRRGGBB format).
    /// </summary>
    public uint[] SectionColors
    {
        get => _sectionColors;
        set => Set(ref _sectionColors, value);
    }

    /// <summary>
    /// Gets a section color by index.
    /// </summary>
    public uint GetSectionColor(int index)
    {
        if (index < 0 || index >= MaxSections) return _sectionColors[0];
        return _sectionColors[index];
    }

    /// <summary>
    /// Sets a section color by index.
    /// </summary>
    public void SetSectionColor(int index, uint color)
    {
        if (index < 0 || index >= MaxSections || !Good(nameof(SectionColors), color)) return;
        _sectionColors[index] = color;
        OnPropertyChanged(nameof(SectionColors));
    }

    /// <summary>
    /// Single coverage color used when IsMultiColoredSections is false (0xRRGGBB).
    /// Default is pale green.
    /// </summary>
    private uint _singleCoverageColor = 0x98FB98; // Pale green (152, 251, 152)
    public uint SingleCoverageColor
    {
        get => _singleCoverageColor;
        set => Set(ref _singleCoverageColor, value);
    }

    // On by default, as AgOpenGPS (ToolSettings setTool_isSectionOffWhenOut = true) and as a
    // new or reset profile here: a fresh install sprayed outside the boundary (#690, finding 10).
    private bool _isSectionOffWhenOut = true;
    public bool IsSectionOffWhenOut
    {
        get => _isSectionOffWhenOut;
        set => SetProperty(ref _isSectionOffWhenOut, value);
    }

    /// <summary>
    /// When true, sections automatically turn off when in headland zone.
    /// </summary>
    private bool _isHeadlandSectionControl = true;
    public bool IsHeadlandSectionControl
    {
        get => _isHeadlandSectionControl;
        set => SetProperty(ref _isHeadlandSectionControl, value);
    }

    private bool _isSectionsNotZones = true;
    public bool IsSectionsNotZones
    {
        get => _isSectionsNotZones;
        set => SetProperty(ref _isSectionsNotZones, value);
    }

    /// <summary>The default section width a new tool starts with, in cm.</summary>
    public const double InitialSectionWidthCm = 100;

    private double _defaultSectionWidth = InitialSectionWidthCm; // cm
    public double DefaultSectionWidth
    {
        get => _defaultSectionWidth;
        // No number (a profile may hold "NaN"): the initial 100 cm, not the last tool's width.
        set => Set(ref _defaultSectionWidth, value);
    }

    // Cutoff is stored and edited in km/h to match the UI label and user
    // expectation. SectionControlService converts to m/s before comparing
    // against the GPS-reported speed.
    private double _slowSpeedCutoff = 0.5;
    public double SlowSpeedCutoff
    {
        get => _slowSpeedCutoff;
        set => Set(ref _slowSpeedCutoff, value);
    }

    /// <summary>
    /// Coverage margin in centimeters. Expands recorded coverage triangles
    /// on each edge to prevent gaps between passes due to GPS drift.
    /// Default 5cm (0.05m) on each side = 10cm total overlap.
    /// </summary>
    private double _coverageMargin = 5.0;
    public double CoverageMargin
    {
        get => _coverageMargin;
        set => Set(ref _coverageMargin, value);
    }

    /// <summary>
    /// Coverage margin in meters (converted from cm).
    /// </summary>
    public double CoverageMarginMeters => _coverageMargin / 100.0;

    // Individual section widths (cm) - up to MaxSections sections
    private double[] _sectionWidths = CreateDefaultSectionWidths();

    private static double[] CreateDefaultSectionWidths()
    {
        var widths = new double[MaxSections];
        for (int i = 0; i < MaxSections; i++) widths[i] = 100;
        return widths;
    }

    /// <summary>
    /// Gets or sets individual section widths in centimeters.
    /// Array of MaxSections values, one per section.
    /// </summary>
    public double[] SectionWidths
    {
        get => _sectionWidths;
        set => Set(ref _sectionWidths, value);
    }

    /// <summary>
    /// Gets or sets a specific section width by index (0..MaxSections-1).
    /// </summary>
    public double GetSectionWidth(int index)
    {
        if (index < 0 || index >= MaxSections) return DefaultSectionWidth;
        return _sectionWidths[index];
    }

    /// <summary>
    /// Sets every section to <paramref name="cm"/>, with one change notification: the operator
    /// changed the section count or the default width (#676).
    /// </summary>
    public void SetAllSectionWidths(double cm)
    {
        if (!Good(nameof(SectionWidths), cm)) return;
        var widths = new double[MaxSections];
        Array.Fill(widths, cm);
        SectionWidths = widths;
        OnPropertyChanged(nameof(TotalSectionWidth));
    }

    /// <summary>
    /// Sets a specific section width by index and raises change notification.
    /// </summary>
    public void SetSectionWidth(int index, double value)
    {
        // The implement's width, the pass spacing and every section's place are sums of these.
        if (index < 0 || index >= MaxSections || !Good(nameof(SectionWidths), value)) return;
        _sectionWidths[index] = value;
        OnPropertyChanged(nameof(SectionWidths));
        OnPropertyChanged(nameof(TotalSectionWidth));
    }

    /// <summary>
    /// Calculates total width of all active sections in meters.
    /// </summary>
    public double TotalSectionWidth
    {
        get
        {
            double total = 0;
            // NumSections is in ConfigurationStore, so we use a simpler approach here
            // This will be calculated properly in the ViewModel
            for (int i = 0; i < MaxSections; i++)
                total += _sectionWidths[i];
            return total / 100.0; // Convert cm to meters
        }
    }

    // Zone configuration
    private int _zones = 2;
    public int Zones
    {
        get => _zones;
        set => Set(ref _zones, value);
    }

    // Zone end sections - which section each zone ends at (up to 8 zones)
    private int[] _zoneRanges = new int[9] { 0, 2, 4, 6, 8, 10, 12, 14, 16 };

    /// <summary>
    /// Gets or sets zone end section indices.
    /// ZoneRanges[0] is always 0 (start), ZoneRanges[i] is the end section of zone i.
    /// </summary>
    public int[] ZoneRanges
    {
        get => _zoneRanges;
        set => Set(ref _zoneRanges, value);
    }

    /// <summary>
    /// Gets the end section for a zone (1-8).
    /// </summary>
    public int GetZoneEndSection(int zoneIndex)
    {
        if (zoneIndex < 1 || zoneIndex > 8) return 0;
        return _zoneRanges[zoneIndex];
    }

    /// <summary>
    /// Sets the end section for a zone (1-8).
    /// </summary>
    public void SetZoneEndSection(int zoneIndex, int endSection)
    {
        if (zoneIndex < 1 || zoneIndex > 8 || !Good(nameof(ZoneRanges), endSection)) return;
        _zoneRanges[zoneIndex] = endSection;
        OnPropertyChanged(nameof(ZoneRanges));
    }

    // Switch configuration
    private bool _isWorkSwitchEnabled;
    public bool IsWorkSwitchEnabled
    {
        get => _isWorkSwitchEnabled;
        set => SetProperty(ref _isWorkSwitchEnabled, value);
    }

    private bool _isWorkSwitchActiveLow;
    public bool IsWorkSwitchActiveLow
    {
        get => _isWorkSwitchActiveLow;
        set => SetProperty(ref _isWorkSwitchActiveLow, value);
    }

    private bool _isWorkSwitchManualSections;
    public bool IsWorkSwitchManualSections
    {
        get => _isWorkSwitchManualSections;
        set => SetProperty(ref _isWorkSwitchManualSections, value);
    }

    private bool _isSteerSwitchEnabled;
    public bool IsSteerSwitchEnabled
    {
        get => _isSteerSwitchEnabled;
        set => SetProperty(ref _isSteerSwitchEnabled, value);
    }

    private bool _isSteerSwitchManualSections;
    public bool IsSteerSwitchManualSections
    {
        get => _isSteerSwitchManualSections;
        set => SetProperty(ref _isSteerSwitchManualSections, value);
    }

    // The implement's picture on the map, drawn at the tool's real hitch points (fork only). None
    // draws the section bars and the hitch line, as before; a picture is drawn only with the tool
    // type it is made for (ToolPicture).
    private ToolPicture _picture = ToolPicture.None;
    public ToolPicture Picture
    {
        get => _picture;
        set => Set(ref _picture, value);
    }

    private string _importedPicture = "";
    /// <summary>
    /// The machine picture a user drew and imported that the map draws for this implement in place of the app's own
    /// (Tool › Type › Imported drawing; the pack's id, <c>MachinePictureService</c>), saved with the tool profile. "" (the
    /// default) draws the app's own picture or the section bars; anything that is not a pack's id is "". Drawing only
    /// (fork only).
    /// </summary>
    public string ImportedPicture
    {
        get => _importedPicture;
        set => SetProperty(ref _importedPicture, MachinePictures.MachinePictureInfo.IsPackId(value) ? value : "");
    }

    /// <summary><see cref="PictureColor"/> of a new tool profile, and of one saved without it: red.</summary>
    public const int DefaultPictureColor = 0xC8322B;
    private int _pictureColor = DefaultPictureColor;
    /// <summary>
    /// The implement's colour on the map (0xRRGGBB), saved with the tool profile: the paint of every picture drawn
    /// from shapes is drawn in it, a combine's header too. A profile saved with no colour, or with the old "own
    /// colours" (-1), is read as <see cref="DefaultPictureColor"/>. Drawing only; fork only.
    /// </summary>
    public int PictureColor
    {
        get => _pictureColor;
        set => Set(ref _pictureColor, value);
    }

    private PaintedAreaLook _paintedArea = PaintedAreaLook.WorkTexture;
    /// <summary>
    /// How the painted area looks with an implement's picture chosen, saved with the tool profile: the texture of the
    /// picture's work (ploughed, mown, sprayed...; the default), the coverage colour with the work's pattern over it,
    /// or the plain coverage colour, as without a picture. Drawing only; fork only.
    /// </summary>
    public PaintedAreaLook PaintedArea
    {
        get => _paintedArea;
        set => Set(ref _paintedArea, value);
    }

    private bool _passesOverLowObstacles;
    /// <summary>
    /// The implement passes over low obstacles (a ditch, a drain: <see cref="ObstacleLevel.Low"/>), as a mounted
    /// sprayer's boom high above the ground, saved with the tool profile; off by definition (a new profile, one saved
    /// without it, an AgOpenGPS import). The choice is the implement's, never the field's or the job's: a change of
    /// job is a change of tool profile, and nothing is switched in the field to be forgotten (a tester, 28 Nov 2026).
    /// What the app does is <see cref="MayPassOverLowObstacles"/>. Fork only.
    /// </summary>
    public bool PassesOverLowObstacles
    {
        get => _passesOverLowObstacles;
        set => SetProperty(ref _passesOverLowObstacles, value);
    }

    /// <summary>
    /// Whether the implement loaded may go over a low obstacle: <see cref="PassesOverLowObstacles"/> on a front-fixed or
    /// rear-fixed tool. A trailed or TBT tool never does, whatever its profile says: its wheels run on the ground
    /// behind the tractor. A profile marked both fixed and trailed or TBT (a file edited by hand) keeps out too: which
    /// it is can't be known, and keeping out is the safe reading (Sourcery on fork #396). The tractor's own wheels
    /// always keep out of a low obstacle. Fork only.
    /// </summary>
    public bool MayPassOverLowObstacles => _passesOverLowObstacles && (IsToolFrontFixed || IsToolRearFixed)
        && !IsToolTrailing && !IsToolTBT;

    /// <summary>The smallest <see cref="TrailingMaxAngle"/> above 0, degrees.</summary>
    public const double MinTrailingMaxAngle = 10;
    /// <summary>The largest <see cref="TrailingMaxAngle"/>, degrees: under AgOpenGPS's jackknife (1.9 rad, 109°).</summary>
    public const double MaxTrailingMaxAngle = 100;
    private double _trailingMaxAngle;
    /// <summary>
    /// The largest angle a trailed implement makes with the tractor, degrees, saved with the tool profile: where its
    /// drawbar touches a rear tyre (a TBT tool: its tank). The tool's position holds it there, as the tyre pushes the
    /// real one round (<c>RigGeometry.HoldTrailedAngle</c>); without it a tractor on full lock folded the drawn drill
    /// over itself (a tester, 1 Dec 2026). 0, the default, is no limit, as AgOpenGPS; up to
    /// <see cref="MaxTrailingMaxAngle"/> (its rule in <c>SettingRules</c>). An operator's edit above 0 and under
    /// <see cref="MinTrailingMaxAngle"/> is refused (<c>VehicleToolLimits</c>), and one read from a file is taken as
    /// <see cref="MinTrailingMaxAngle"/> (<c>RigGeometry.TrailedMaxAngle</c>). Fork only.
    /// </summary>
    public double TrailingMaxAngle
    {
        get => _trailingMaxAngle;
        set => Set(ref _trailingMaxAngle, value);
    }

    /// <summary>The largest <see cref="SteerTrimInWork"/> either way, degrees.</summary>
    public const double MaxSteerTrimInWork = 5;
    private double _steerTrimInWork;
    /// <summary>
    /// The steer angle this implement needs in work to drive straight, beside the tractor's own zero, degrees (+ right,
    /// as the steer angle), saved with the tool profile. An implement that pulls to one side in the ground (a seed
    /// drill's angled discs) needs the wheels turned a little the other way: on a tester's tractor the angle to drive
    /// straight was 0.15° with the drill lifted and 1.4° sowing, so one WAS zero left the tractor 9 cm beside its line
    /// one way or the other (9 Dec 2026). The steering adds it to the angle asked while the work switch says in work
    /// (<c>SteerTrimService</c>), and Smart WAS learns it from the readings taken in work. 0, the default, adds nothing;
    /// up to ±<see cref="MaxSteerTrimInWork"/> (its rule in <c>SettingRules</c>). Fork only.
    /// </summary>
    public double SteerTrimInWork
    {
        get => _steerTrimInWork;
        set => Set(ref _steerTrimInWork, value);
    }

    /// <summary>The most rows a section can have (<see cref="RowsPerSection"/>).</summary>
    public const int MaxRowsPerSection = 48;

    private int _rowsPerSection = 1;
    /// <summary>
    /// Crop rows in each section (Tool › Sections), 1 by default: a planter with a clutch on every row. With the
    /// sections' count and widths it is all SureTrack needs to know where the implement's rows are
    /// (<see cref="Tool.ImplementRows"/>).
    /// </summary>
    public int RowsPerSection
    {
        get => _rowsPerSection;
        set => Set(ref _rowsPerSection, value);
    }

    // SureTrack row-unit geometry (Phase 3 of PR #292 / Issue #954)
    private double _sureTrackRowLateralOffset;
    /// <summary>Lateral offset (y_0, metres, + = right) of the rows from the places the sections give them.</summary>
    public double SureTrackRowLateralOffset
    {
        get => _sureTrackRowLateralOffset;
        set => Set(ref _sureTrackRowLateralOffset, value);
    }

    private double _sureTrackRowLongitudinalOffset;
    /// <summary>Longitudinal offset (x_0, metres, + = forward) of the row units from the implement working point.</summary>
    public double SureTrackRowLongitudinalOffset
    {
        get => _sureTrackRowLongitudinalOffset;
        set => Set(ref _sureTrackRowLongitudinalOffset, value);
    }

    // SureTrack downstream cross-width guidance (Phase 4 of PR #292 / Issue #954)
    private int _sureTrackAlignmentMode; // SureTrackAlignmentMode: 0 Auto, 1 BetweenRows, 2 OnRow
    /// <summary>How the downstream implement's centreline aligns to crop rows (0 Auto, 1 BetweenRows, 2 OnRow).</summary>
    public int SureTrackAlignmentMode
    {
        get => _sureTrackAlignmentMode;
        set => Set(ref _sureTrackAlignmentMode, value);
    }

    private bool _sureTrackAvoidGuessRows;
    /// <summary>When true, downstream passes stay strictly within each source planter pass
    /// instead of straddling guess rows between adjacent planter passes (ideal for corn heads).</summary>
    public bool SureTrackAvoidGuessRows
    {
        get => _sureTrackAvoidGuessRows;
        set => SetProperty(ref _sureTrackAvoidGuessRows, value);
    }

    private int _sureTrackRowPhaseShift;
    /// <summary>Whole-row lateral shift applied to continuous cross-width pass tiling.</summary>
    public int SureTrackRowPhaseShift
    {
        get => _sureTrackRowPhaseShift;
        set => Set(ref _sureTrackRowPhaseShift, value);
    }

    private bool _sureTrackShowGuessRows = true;
    /// <summary>When true, highlights guess-row seams between adjacent source planter passes on the map.</summary>
    public bool SureTrackShowGuessRows
    {
        get => _sureTrackShowGuessRows;
        set => SetProperty(ref _sureTrackShowGuessRows, value);
    }

    /// <summary>
    /// Gets the current tool type as a string for display
    /// </summary>
    public string CurrentToolType
    {
        get
        {
            if (IsToolFrontFixed) return "Front Fixed";
            if (IsToolRearFixed) return "Rear Fixed";
            if (IsToolTBT) return "TBT";
            if (IsToolTrailing) return "Trailing";
            return "None";
        }
    }

    // ── Passive Implement Steering (Phase 8) ───────────────────────────
    public const double DefaultImplementAntennaHeight = 2.0;
    public const double DefaultMaxWorkingPointErrorM = 1.5;
    public const double DefaultMaxArticulationAngleDeg = 55.0;

    private bool _isPassiveSteerEnabled;
    /// <summary>When true, AutoSteer guides the implement working point onto the active AB line or curve via MPC.</summary>
    public bool IsPassiveSteerEnabled
    {
        get => _isPassiveSteerEnabled;
        set => SetProperty(ref _isPassiveSteerEnabled, value);
    }

    private double _implementAntennaHeight = DefaultImplementAntennaHeight;
    /// <summary>Height of the implement GPS antenna above ground (m).</summary>
    public double ImplementAntennaHeight
    {
        get => _implementAntennaHeight;
        set => Set(ref _implementAntennaHeight, value);
    }

    private double _implementAntennaBehindAxle;
    /// <summary>Fore/aft offset of the implement GPS antenna from the implement axle (m; + behind, - ahead).</summary>
    public double ImplementAntennaBehindAxle
    {
        get => _implementAntennaBehindAxle;
        set => Set(ref _implementAntennaBehindAxle, value);
    }

    private double _implementAntennaOffset;
    /// <summary>Lateral offset of the implement GPS antenna from the implement centerline (m; + right, - left).</summary>
    public double ImplementAntennaOffset
    {
        get => _implementAntennaOffset;
        set => Set(ref _implementAntennaOffset, value);
    }

    private double _tankRearHitchLength;
    /// <summary>TBT only: distance from the tow-between tank axle back to the rear seeder hitch pin (m).</summary>
    public double TankRearHitchLength
    {
        get => _tankRearHitchLength;
        set => Set(ref _tankRearHitchLength, value);
    }

    private double _maxWorkingPointErrorM = DefaultMaxWorkingPointErrorM;
    /// <summary>Maximum allowed implement working-point cross-track error (m) while engaged before safety disengage.</summary>
    public double MaxWorkingPointErrorM
    {
        get => _maxWorkingPointErrorM;
        set => Set(ref _maxWorkingPointErrorM, value);
    }

    private double _maxArticulationAngleDeg = DefaultMaxArticulationAngleDeg;
    /// <summary>Maximum allowed hitch articulation angle (deg) before jackknife safety disengage.</summary>
    public double MaxArticulationAngleDeg
    {
        get => _maxArticulationAngleDeg;
        set => Set(ref _maxArticulationAngleDeg, value);
    }

    /// <summary>
    /// Sets the tool type, clearing other flags
    /// </summary>
    public void SetToolType(string toolType)
    {
        IsToolTrailing = false;
        IsToolTBT = false;
        IsToolRearFixed = false;
        IsToolFrontFixed = false;

        switch (toolType.ToLowerInvariant())
        {
            case "front":
                IsToolFrontFixed = true;
                break;
            case "rear":
                IsToolRearFixed = true;
                break;
            case "tbt":
                IsToolTBT = true;
                break;
            case "trailing":
                IsToolTrailing = true;
                break;
        }

        OnPropertyChanged(nameof(CurrentToolType));
    }
}

/// <summary>How the painted area looks with an implement's picture chosen (<see cref="ToolConfig.PaintedArea"/>;
/// fork only).</summary>
public enum PaintedAreaLook
{
    /// <summary>The texture of the picture's work: its own colours (js/work-textures.js).</summary>
    WorkTexture = 0,
    /// <summary>The coverage colour (one, or each section's) with the work's pattern over it.</summary>
    ColourWithPattern = 1,
    /// <summary>The plain coverage colour, as without a picture.</summary>
    PlainColour = 2,
}

/// <summary>The implement's picture on the map (fork only). Each one is drawn at the tool's real
/// hitch points, to scale, and only with the tool type and the vehicle types it is made for.</summary>
public enum ToolPicture
{
    /// <summary>The section bars and the hitch line only.</summary>
    None = 0,
    /// <summary>A semi-mounted seed drill (trailing tool): the headstock on the tractor's lower links,
    /// the drill swinging about its drawbar pin (Vehicle hitch), its wheels Trailing hitch behind it.</summary>
    SeedDrill = 1,
    /// <summary>A front sprayer boom (front-fixed tool) at the working point, with its tank on the
    /// rear lower links (Vehicle rear 3-point hitch).</summary>
    FrontSprayer = 2,
    /// <summary>A combine's grain header with its reel (front-fixed tool on a harvester), as wide as the tool.</summary>
    GrainHeader = 3,
    /// <summary>A combine's maize header, a row unit every 75 cm (front-fixed tool on a harvester), as wide as the tool.</summary>
    MaizeHeader = 4,
    /// <summary>A one-axle manure spreader on the drawbar pin (trailing tool), its beaters at the working
    /// line, spreading as wide as the tool.</summary>
    ManureSpreader = 5,
    /// <summary>A centre-pivot mower conditioner (trailing tool): the swivel on the lower links (Vehicle
    /// hitch), the machine swung to the side still standing, the other side every pass.</summary>
    MowerConditioner = 6,
    /// <summary>A quick disc harrow on the rear 3-point hitch: two rows of discs, spring tines and a
    /// packer roller, as wide as the tool.</summary>
    QuickDiscHarrow = 7,
    /// <summary>A semi-mounted roller (trailing tool): its pivot on a bar on the lower links (Vehicle
    /// hitch), a row of spring tines ahead of the roller, as wide as the tool.</summary>
    Roller = 8,
    /// <summary>A mounted reversible plough on the rear 3-point hitch, 2 to 7 bodies (one every 40 cm or so of
    /// the tool's width), turned over at every U-turn: the bodies throw the soil towards the land ploughed
    /// before; on a tractor or an articulated tractor.</summary>
    ReversiblePlough = 9,
    /// <summary>A trailed disc harrow on the drawbar pin (trailing tool), four gangs in an X and its
    /// wheels between them, as wide as the tool; on a tractor or an articulated tractor.</summary>
    DiscHarrowTrailed = 10,
    /// <summary>A disc mower on the rear 3-point hitch, its cutter bar where the tool offset puts it
    /// (beside the tractor), as wide as the tool.</summary>
    RearSideMower = 11,
    /// <summary>A disc harrow on the rear 3-point hitch, four gangs in an X, as wide as the tool.</summary>
    DiscHarrowMounted = 12,
    /// <summary>A twin-disc fertiliser spreader on the rear 3-point hitch, its spread as wide as the tool.</summary>
    FertiliserSpreader = 13,
    /// <summary>A semi-mounted reversible plough (trailing tool): its swivel behind the lower links (Vehicle
    /// hitch), 5 to 12 bodies on a long beam, turned over at every U-turn; on a tractor or an articulated
    /// tractor.</summary>
    SemiMountedPlough = 14,
    /// <summary>A reversible disc plough on the rear 3-point hitch, 2 to 6 discs (one every 30 cm or so of the
    /// tool's width), its beam swung across at every U-turn; on a tractor or an articulated tractor.</summary>
    DiscPlough = 15,
    /// <summary>A rotary rake with one rotor on the rear 3-point hitch, as wide as the tool, the swath on its left.</summary>
    RakeOneRotor = 16,
    /// <summary>A trailed rotary rake with two rotors side by side (trailing tool), the swath between them.</summary>
    RakeTwinCentre = 17,
    /// <summary>A trailed rotary rake with two rotors one behind the other (trailing tool), the swath on the right.</summary>
    RakeTwinSide = 18,
    /// <summary>A trailed rotary rake with four rotors (trailing tool), the swath in the middle; on a tractor or an
    /// articulated tractor.</summary>
    RakeFour = 19,
    /// <summary>A trailed finger-wheel rake in a V (trailing tool), the swath at its point.</summary>
    WheelRake = 20,
    /// <summary>An air seeder with its cart between the tractor and the tine bar (TBT tool); on a tractor or an
    /// articulated tractor.</summary>
    AirSeederCartBetween = 21,
    /// <summary>An air seeder with its cart pulled behind the tine bar (trailing tool); on a tractor or an articulated
    /// tractor.</summary>
    AirSeederCartBehind = 22,
    /// <summary>A precision planter on the rear 3-point hitch, its hopper on the tractor's front linkage.</summary>
    PlanterFrontHopper = 23,
    /// <summary>A wide trailed precision planter (trailing tool), its tanks on the centre frame; on a tractor or an
    /// articulated tractor.</summary>
    PlanterTrailed = 24,
    /// <summary>A power harrow on the rear 3-point hitch: its rotors on the working line, a packer roller
    /// behind.</summary>
    PowerHarrow = 25,
    /// <summary>A power harrow with a seed drill on it (rear 3-point hitch): the harrow, the packer roller, the hopper
    /// and the coulters, the coulters on the working line.</summary>
    PowerHarrowDrill = 26,
    /// <summary>A sprayer on the rear 3-point hitch: its tank on the links, the boom on the working line.</summary>
    MountedSprayer = 27,
    /// <summary>A disc mower on the front linkage (front fixed), its cutter bar on the working line.</summary>
    FrontMower = 28,
    /// <summary>A triple mower: two disc mowers on the rear 3-point hitch spread out either side (their cutter bars on
    /// the working line, the tool's width over both) and a third on the front linkage.</summary>
    TripleMower = 29,
    /// <summary>A rotary tedder on the rear 3-point hitch: a rotor every 1.3 m or so of the width on the working
    /// line.</summary>
    Tedder = 30,
    /// <summary>A subsoiler on the rear 3-point hitch: a leg every 60 cm or so, the points on the working line, a
    /// packer roller behind.</summary>
    Subsoiler = 31,
}
