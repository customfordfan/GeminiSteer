// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace AgOpenWeb.Models;

/// <summary>
/// The fork's extras that can be switched off from the app menu's *Fork Extras* page (fork only). On is
/// what the fork does; off is the official app's way at that point. Every extra is on by default but those
/// marked <see cref="ForkExtraInfo.OffByDefault"/>, and a settings file names only the ones switched away from
/// that (<see cref="AppSettings.ForkExtrasOff"/>, <see cref="AppSettings.ForkExtrasOn"/>), so an extra added
/// later starts as it is by default. The first three are the official <see cref="FeatureSwitches"/> (the same bits).
/// </summary>
[Flags]
public enum ForkExtra : uint
{
    None = 0,
    /// <summary>The ISOBUS virtual terminal (VT cards), with the gateway browsing. Changes at the next start.</summary>
    VirtualTerminal = 1,
    /// <summary>Web cards, and with them the card pane (the sprayer and seed drill modules' pages).</summary>
    WebCards = 2,
    /// <summary>AgShare upload and download.</summary>
    AgShare = 4,
    /// <summary>The field data card opens beside the right-hand buttons; official: under the fix readout, over the map.</summary>
    FieldCardBesideButtons = 8,
    /// <summary>The field card's and the Stats line's Rate counts the sections that are on; official: the whole implement.</summary>
    RateBySectionsOn = 16,
    /// <summary>
    /// The ground left to paint and the time left at the job's pace, counted by the host on the coverage map, the
    /// Pace row, and the Work time and Sections on rows (the job's <c>JobPace</c>); official: the boundary less the area
    /// worked, the time at the speed times the whole implement, no work time.
    /// </summary>
    FieldLeftAndTimeLeft = 32,
    /// <summary>The warning to slow down before a bend round a Go around obstacle; official: no such warning.</summary>
    GoAroundSlowDownWarning = 64,
    /// <summary>Speeds read "km/h"; official: "kph".</summary>
    KmPerHour = 128,
    /// <summary>The warning to slow down before an automatic U-turn the steering would go wide on; official: no such warning.</summary>
    UTurnSlowDownWarning = 256,
    /// <summary>
    /// A front implement round a bend: the pivot steers inside the bend so the implement runs on the pass
    /// (<c>FrontToolLine</c>), and near the line the wheels follow its own bend (<c>FrontToolFollower</c>); official: the
    /// pivot steers the pass itself, by Pure Pursuit or Stanley. Changes only with AutoSteer off.
    /// </summary>
    FrontImplementBends = 512,
    /// <summary>
    /// AutoSteer joining a line sideways beside a hard fence drives an S that keeps the implement inside, or goes off
    /// when none fits (<c>SideStep</c>); official: the line is joined as anywhere else. Changes only with AutoSteer off.
    /// </summary>
    SideStepBesideHardFence = 1024,
    /// <summary>
    /// The simulator's 10x runs time ten times faster at the speed shown (<c>MotionClock</c>, <c>SimulatorTimeLapse</c>);
    /// official: the simulated tractor drives at ten times the speed set. Changes only with the 10x off.
    /// </summary>
    SimulatorTimeLapse = 2048,
    /// <summary>
    /// The U-turn skip button's mode and rows are the field's own (<c>UTurnSkip.json</c>), read when it opens and written
    /// at each change; official: kept in memory only, the last field's choice carried to the next field opened.
    /// </summary>
    UTurnSkipPerField = 4096,
    /// <summary>
    /// The diagnostics line under the status bar (FPS, LINK, CTRL) shown from the page; official: only with the
    /// <c>.show_dev_overlay</c> marker file, read when AgOpenWeb starts (<c>DevOverlayMarker</c>), which still works.
    /// Off by default, as official.
    /// </summary>
    DiagnosticsLine = 8192,
    /// <summary>
    /// Obstacles chosen as Go around (the pass bent round them), obstacles marked Low (a ditch an implement's profile may
    /// pass over) and the boundary list's obstacle tools (circles, an obstacle drawn on the map, Round all, Size all,
    /// ticked to delete together). Off, the choice and the level are kept but not used, as official reads the fork's
    /// file: a Go around obstacle gets a U-turn before it and a low one is hard (the GPS cycle's door:
    /// <c>ObstaclesAsOfficial</c>), and the page hides the Go around column, Low, the tools and their settings.
    /// </summary>
    Obstacles = 16384,
    /// <summary>
    /// The U-turn tab's settings of the fork: driving across a headland gap (<c>UTurnCrossGap</c>), joining a new line
    /// at the start of the pass (<c>LineEntryMode</c>), the way through the headland at a dead end (<c>DeadEndWay</c>),
    /// U-turns planned for a front or trailed implement (<c>UTurnForFrontTool</c>, <c>UTurnForTrailedTool</c>), the
    /// teardrop U-turn (<c>UTurnTeardrop</c>) and U-turns near the crop (<c>UTurnNearCrop</c>). Off, the settings are
    /// kept but not used, as official has none of them: turned at the first crossing, the nearest point of the line,
    /// AutoSteer off at a dead end, turns planned for the tractor, no teardrop, turns at the turn line; the page hides them.
    /// </summary>
    UTurnExtras = 32768,
    /// <summary>
    /// The field tools of the fork: Offset Fix › Move the field instead (<c>field.move</c>), Field Builder › Headland ›
    /// Along the Passes (<c>headland.alongPasses</c>) and the field card's Unpainted in an area (<c>area.select</c>).
    /// Off, as official has none of them: the page hides them, the host takes none of their commands and an area being
    /// looked at is cleared. A headland already made along the passes stays the field's headland.
    /// </summary>
    FieldTools = 65536,
    /// <summary>
    /// The fork's steering tests: the Steer Wizard's Tune steering step (<c>TuneSteeringStepViewModel</c>), the AutoSteer
    /// page's Tune on Line (<c>linetune.*</c>) and the sim bar's Bench (<c>sim.driveSteering</c>: the simulator moves the
    /// real steering). Off, as official has none of them: the step is left out of the wizard, the page hides the two
    /// buttons, the host takes no start of either, and a line tune running stops and Bench goes off. Switched only with
    /// AutoSteer off.
    /// </summary>
    SteerTests = 131072,
    /// <summary>
    /// The fork's map drawings: the implement's picture (<c>ToolConfig.Picture</c>) and its colour, the painted area's
    /// texture (<c>ToolConfig.PaintedArea</c>), the vehicle's colour (<c>VehicleConfig.Color</c>), dual wheels
    /// (<c>VehicleConfig.DualWheels</c>), rolling wheels (<c>DisplayConfig.RollingWheels</c>), the tractor's tail and
    /// brake lights on its mudguards, the 3-point links drawn to an implement's pins, and the green path of a U-turn and
    /// of a way onto a pass drawn where a front or a trailed implement goes. Off, as official draws the map: the section
    /// bars, the plain coverage colour, the vehicle pictures as they are and those paths as planned, for the tractor. The
    /// page's doors, and one on the host for the paths (<c>SceneProjector.WhereTheToolGoes</c>: drawing only, nothing
    /// steered or checked changes); the settings are hidden and kept. With the pictures go a reversible plough's and a
    /// centre-pivot mower conditioner's sections on the side where they work (<c>ImplementWorkSide.Shift</c>): off,
    /// where the tool settings put them, as official.
    /// </summary>
    MapDrawings = 262144,
    /// <summary>
    /// The fork's bug report: Take Screenshot, and the choice to leave the field's background image out (off by
    /// default). Off, as official: no screenshot button and the background image always in. The page only. Send Report
    /// goes to Renato's version's own report service either way (<c>app.bugReport.sendFork</c>, taken with the extra
    /// off): the official maintainers' service takes reports only from builds of the official repository (Chris,
    /// 17 Dec 2026), so it was a dead end for this version, and the panel no longer offers it.
    /// </summary>
    BugReport = 524288,
    /// <summary>
    /// The map's SIM button (the simulator bar's launcher, shown while the bar is closed) shows only while the simulator
    /// is on, so a simulator left running is still seen and one tap from its Stop; the bar is opened from the app menu's
    /// Simulator. Off, as official: the SIM button shows whenever the bar is closed. The page only.
    /// </summary>
    SimButtonOnlyWhileSimulatorOn = 1048576,
    /// <summary>
    /// The map's camera pad folded: zoom − and + always there, with a view button between them that opens the tilt
    /// (▲ ▼) and the camera mode (H / N / M / C) for 10 s after the last press on the pad; open while the camera is moved
    /// by hand, so its mode button brings the map back to the tractor. The roll gauge sits lower, in the room freed. Off,
    /// as official: the whole pad always shown. The page only.
    /// </summary>
    CameraPadFolded = 2097152,
    /// <summary>
    /// The buttons hidden on the *Bar Buttons* page (<see cref="BarButtons"/>) are hidden from the map's bars. Off, as
    /// official: every button shows; the choice is kept. The page only.
    /// </summary>
    BarButtonsHidden = 4194304,
    /// <summary>
    /// Each implement (tool profile) keeps its own headland, U-turn skip choice and chosen line in each field
    /// (<c>PerImplement.json</c>, <c>PerImplementService</c>): loading another tool profile, or opening the field with
    /// it, puts that implement's in the field, and one with no headland of its own yet is offered one in whole passes of
    /// its width. Off, as official: the field has one headland, one skip choice and one line, whatever the implement.
    /// </summary>
    PerImplement = 8388608,
    /// <summary>
    /// The field data card see-through and compact: its background as solid as Screen &amp; Alerts › Field Card
    /// Background sets (<see cref="Configuration.DisplayConfig.FieldCardOpacity"/>), its words with a halo so they still
    /// read over the map, and its rows and buttons closer together, for a screen at UI size 115 % or 150 %. Off, as
    /// official: a solid card spaced as before; the setting is hidden and kept. The page only.
    /// </summary>
    FieldCardSeeThrough = 16777216,
    /// <summary>
    /// The official app's search U-turn planner (Plans/UTURN_PLANNER_BUILD_PLAN.md) makes the U-turns, as in the official
    /// app since it was switched on for everyone. Off, the method before it makes them, with the fork's U-turn settings
    /// that only it reads (the headland gap, the dead end's way, U-turns planned for a front or trailed implement, the
    /// teardrop, U-turns near the crop), as <c>AGOPENWEB_FEATURES=oldturn</c> does (<see cref="SwitchedFeature.OldUTurn"/>),
    /// which also keeps it off. Two of the fork's AutoSteer guards stand aside with the planner (an obstacle ahead with
    /// no turn before it, a line joined in the headland that runs out of the field). On by default (Renato, 12 Dec 2026:
    /// the fork follows the official app); a change takes effect at the next start, as the GPS pipeline is given the
    /// planner when it is made (<see cref="PlannerAtStart"/>). Key and bit kept from when it was off by default: a
    /// settings file that named it on keeps it on.
    /// </summary>
    UTurnPlanner = 33554432,
    /// <summary>
    /// The whole day's logs kept on this computer (<c>DayLogService</c>): every GPS cycle as a bug report's
    /// <c>gps_data_log.csv</c> has it and every line of the app's log, a file each per day in <c>DayLogs/</c>, and a
    /// report to Renato carries what was written since the last one sent, with the implement's GPS. Off, as official:
    /// nothing written, and a report has the last 5 minutes of the GPS cycle and the log's last lines kept in memory.
    /// </summary>
    DayLogs = 67108864,
    /// <summary>
    /// Each implement's own steer angle in work (<c>ToolConfig.SteerTrimInWork</c>, <c>SteerTrimService</c>): added to
    /// the angle the steering is asked for while the work switch says in work, eased in and out, and Smart WAS learning
    /// it from the readings taken in work and the tractor's zero from the others. Off, as official: one WAS zero for
    /// every implement, nothing added, and Smart WAS takes every reading for the WAS zero; the setting is hidden and
    /// kept. Switched only with AutoSteer off.
    /// </summary>
    SteerTrim = 134217728,
    /// <summary>
    /// The XTE display filter (<c>AutoSteerConfig.XteFilterMinCm</c> and <c>XteFilterSeconds</c>, <c>js/xte-filter.js</c>):
    /// the light bar shows a small distance from the line as 0 until it has lasted the set time on one side, and a
    /// larger one at once; the lights, the arrow and the card pane's strip follow the number shown. The page only:
    /// the steering, the PGNs, the GPS log, the logs and a bug report keep the real distance. A tap on the number opens
    /// its settings. Off by definition, as official: the light bar shows the real distance and the settings are hidden
    /// and kept. Asked by an installer for customers who find the number fidgety (DaneR's AgOpenWeb has it, 18 Dec 2026).
    /// </summary>
    XteDisplayFilter = 268435456,
    // 536870912 and 1073741824 were the background behind the light bar's number and the Android app's full screen
    // button: the official app took both (#1107, #1110, 20 Dec 2026) and does them always, so their switches went. The
    // two bits are free; a key saved for them is left out on reading (FromKeys).
    /// <summary> Coloured bands under AutoSteer Configuration's Steer Response slider (the look-ahead hold): red from 1 to
    /// 2, too aggressive; green from 2 to 3.5, the values most used; orange from 3.5 to 10, too slow (an installer, 19 Dec
    /// 2026: "numbers are often confusing to some"). A guide only. Off by definition, as official: the slider alone. The
    /// page only. The last of the 32 bits: a next extra takes one of the two free bits above, then the list is made wider. </summary>
    SteerResponseColours = 2147483648,
}

/// <summary>One extra on the page: its bit, the key it is saved and sent under, and its name.</summary>
/// <param name="AtNextStart">A change takes effect only when AgOpenWeb starts again.</param>
/// <param name="OnlyWithAutoSteerOff">It changes the steering: switched on or off only while AutoSteer is off.</param>
/// <param name="OnlyWithSimulator10xOff">It changes what the simulator's 10x does: switched only while the 10x is off.</param>
/// <param name="OffByDefault">Off until switched on (the official app's way), where every other extra starts on.</param>
public sealed record ForkExtraInfo(ForkExtra Extra, string Key, string Name, bool AtNextStart = false,
    bool OnlyWithAutoSteerOff = false, bool OnlyWithSimulator10xOff = false, bool OffByDefault = false);

/// <summary>The list of the fork's extras that can be switched off, and their saved form (fork only).</summary>
public static class ForkExtras
{
    /// <summary>
    /// Every switchable extra, in the page's order: by the page's groups (<c>FX_GROUPS</c>), named in the comments. The
    /// page's own list (<c>js/fork-extras.js</c>) has the same keys in the same order, and a new extra goes in its group.
    /// </summary>
    public static IReadOnlyList<ForkExtraInfo> All { get; } = new[]
    {
        // Steering
        new ForkExtraInfo(ForkExtra.FrontImplementBends, "frontBends", "A front implement round bends",
            OnlyWithAutoSteerOff: true),
        new ForkExtraInfo(ForkExtra.SideStepBesideHardFence, "sideStep", "An S onto a line beside a hard fence",
            OnlyWithAutoSteerOff: true),
        new ForkExtraInfo(ForkExtra.SteerTests, "steerTests", "Steering tests: Tune steering, Tune on Line, Bench",
            OnlyWithAutoSteerOff: true),
        new ForkExtraInfo(ForkExtra.SteerTrim, "steerTrim", "Each implement's own steer angle in work",
            OnlyWithAutoSteerOff: true),
        new ForkExtraInfo(ForkExtra.SteerResponseColours, "steerResponseColours", "Colours on the Steer Response slider",
            OffByDefault: true),
        // U-turns
        new ForkExtraInfo(ForkExtra.UTurnExtras, "uTurnExtras", "The U-turn tab's extras", OnlyWithAutoSteerOff: true),
        new ForkExtraInfo(ForkExtra.UTurnSlowDownWarning, "uTurnSlowDown", "Slow down before a U-turn"),
        new ForkExtraInfo(ForkExtra.UTurnSkipPerField, "uTurnSkipPerField", "U-turn skip kept per field"),
        new ForkExtraInfo(ForkExtra.UTurnPlanner, "uTurnPlanner", "U-turns by the search planner", AtNextStart: true),
        // Field, headland and obstacles
        new ForkExtraInfo(ForkExtra.Obstacles, "obstacles", "Go around, low obstacles and the obstacle tools",
            OnlyWithAutoSteerOff: true),
        new ForkExtraInfo(ForkExtra.GoAroundSlowDownWarning, "goAroundSlowDown", "Slow down before a Go around bend"),
        new ForkExtraInfo(ForkExtra.FieldTools, "fieldTools", "Field tools: move the field, Along the Passes, unpainted in an area"),
        new ForkExtraInfo(ForkExtra.PerImplement, "perImplement", "Headland, U-turn skip and line kept per implement"),
        // Field card
        new ForkExtraInfo(ForkExtra.FieldCardBesideButtons, "fieldCard", "Field card beside the buttons"),
        new ForkExtraInfo(ForkExtra.FieldCardSeeThrough, "fieldCardLook", "Field card see-through and compact"),
        new ForkExtraInfo(ForkExtra.RateBySectionsOn, "rate", "Rate counts the sections on"),
        new ForkExtraInfo(ForkExtra.FieldLeftAndTimeLeft, "fieldLeft", "Ground left, time left and work time"),
        // Map and screen
        new ForkExtraInfo(ForkExtra.MapDrawings, "mapDrawings", "Map drawings: implement pictures, colours, texture, wheels and lights"),
        new ForkExtraInfo(ForkExtra.CameraPadFolded, "cameraPad", "Tilt and view buttons folded away until asked for"),
        new ForkExtraInfo(ForkExtra.BarButtonsHidden, "barButtons", "Buttons hidden on the Bar Buttons page"),
        new ForkExtraInfo(ForkExtra.KmPerHour, "kmh", "Speeds in km/h"),
        new ForkExtraInfo(ForkExtra.XteDisplayFilter, "xteFilter", "XTE display filter", OffByDefault: true),
        // Simulator
        new ForkExtraInfo(ForkExtra.SimulatorTimeLapse, "timeLapse", "The simulator's 10x is a time-lapse",
            OnlyWithSimulator10xOff: true),
        new ForkExtraInfo(ForkExtra.SimButtonOnlyWhileSimulatorOn, "simButton", "SIM button on the map only while the simulator is on"),
        // Bug reports, logs and diagnostics
        new ForkExtraInfo(ForkExtra.BugReport, "bugReport", "Bug report: screenshot and field image"),
        // Off by definition (Renato, 19 Dec 2026): others run the fork now, and a whole day of GPS positions kept on
        // their computer, and sent with a report, is theirs to choose.
        new ForkExtraInfo(ForkExtra.DayLogs, "dayLogs", "Whole day's logs kept, and sent with a report to Renato", OffByDefault: true),
        new ForkExtraInfo(ForkExtra.DiagnosticsLine, "diagLine", "Diagnostics line (FPS, LINK, CTRL)", OffByDefault: true),
        // Cards and AgShare (off in the official app)
        new ForkExtraInfo(ForkExtra.WebCards, "webCards", "Web cards"),
        new ForkExtraInfo(ForkExtra.VirtualTerminal, "vt", "ISOBUS virtual terminal", AtNextStart: true),
        new ForkExtraInfo(ForkExtra.AgShare, "agShare", "AgShare"),
    };

    /// <summary>The extras that are off until switched on: what a new settings file has off.</summary>
    public static ForkExtra OffByDefault { get; } =
        All.Where(x => x.OffByDefault).Aggregate(ForkExtra.None, (set, x) => set | x.Extra);

    /// <summary>
    /// The extra a web command belongs to, or <see cref="ForkExtra.None"/>: the command of an extra switched off is not
    /// taken (its controls are hidden, and an old page or a second screen can't reach it), as
    /// <see cref="FeatureSwitches.Allows"/> does for the official features. <paramref name="arg"/> is the command's
    /// argument: the obstacle list's commands carry the official choices too, and only the fork's (Go around, Low) are
    /// the extra's.
    /// </summary>
    public static ForkExtra OwnerOf(string cmd, string? arg = null) => cmd switch
    {
        "field.move" or "headland.alongPasses" or "area.select" => ForkExtra.FieldTools,
        "linetune.start" or "linetune.accept" or "sim.driveSteering" => ForkExtra.SteerTests,
        // The obstacle tools (round obstacles, one drawn on the map) and the fork's two choices. U-turn, drive through,
        // hard, soft and deleting are the official app's and are taken with the extra off.
        "boundary.circle.add" or "boundary.circle.diameter" or "boundary.circle.diameterAll" or "boundary.circle.move"
            or "boundary.circle.round" or "boundary.circle.roundAll" or "boundary.obstacle.fromMapPoints" => ForkExtra.Obstacles,
        "boundary.atObstacle" when ChoiceOf(arg) == ObstacleActionNames.GoRound => ForkExtra.Obstacles,
        "boundary.atObstacleAll" when arg == ObstacleActionNames.GoRound => ForkExtra.Obstacles,
        "boundary.level" when ChoiceOf(arg) == ObstacleLevelNames.Low => ForkExtra.Obstacles,
        // The machine pictures users import (their import route asks the same of the store).
        "machinePictures.delete" => ForkExtra.MapDrawings,
        _ => ForkExtra.None,
    };

    /// <summary>The choice in a list row's <c>index:choice</c>, read as the wiring reads it (after the first colon).</summary>
    private static string? ChoiceOf(string? arg) => arg?[(arg.IndexOf(':') + 1)..];

    /// <summary>Whether the host takes <paramref name="cmd"/> (with <paramref name="arg"/>) with the extras
    /// <paramref name="off"/> switched off.</summary>
    public static bool Takes(string cmd, ForkExtra off, string? arg = null) => (OwnerOf(cmd, arg) & off) == 0;

    /// <summary>The extra saved and sent under <paramref name="key"/>, or null for a key no extra has.</summary>
    public static ForkExtraInfo? Find(string key) => All.FirstOrDefault(x => x.Key == key);

    /// <summary>The extras the saved keys name; a key no extra has (one taken out since) is left out.</summary>
    public static ForkExtra FromKeys(IEnumerable<string>? keys)
    {
        var set = ForkExtra.None;
        foreach (var k in keys ?? Array.Empty<string>())
            if (Find(k) is { } x) set |= x.Extra;
        return set;
    }

    /// <summary>The keys of the extras in <paramref name="set"/>, in the page's order, to be saved.</summary>
    public static List<string> ToKeys(ForkExtra set) => All.Where(x => (set & x.Extra) != 0).Select(x => x.Key).ToList();

    /// <summary>
    /// The extras off, as a settings file keeps them: the ones named off, and the ones off by default unless named
    /// on. A settings file from before an extra off by default has it off.
    /// </summary>
    public static ForkExtra FromSaved(IEnumerable<string>? off, IEnumerable<string>? on) =>
        FromKeys(off) | (OffByDefault & ~FromKeys(on));

    /// <summary>What a settings file names off: the extras on by default that are off in <paramref name="off"/>.</summary>
    public static List<string> ToSavedOff(ForkExtra off) => ToKeys(off & ~OffByDefault);

    /// <summary>What a settings file names on: the extras off by default that are on (not in <paramref name="off"/>).</summary>
    public static List<string> ToSavedOn(ForkExtra off) => ToKeys(OffByDefault & ~off);

    /// <summary>
    /// Whether a backend started with the extras <paramref name="off"/> plans its U-turns with the search planner: with
    /// <see cref="ForkExtra.UTurnPlanner"/> on and no <c>oldturn</c> in <paramref name="features"/> (the value of
    /// <c>AGOPENWEB_FEATURES</c>, read afresh: on Android and iOS the process outlives a backend, and
    /// <see cref="FeatureSwitches.Enabled"/> holds the last one's), as the official app plans with it unless
    /// <c>oldturn</c> is set.
    /// </summary>
    public static bool PlannerAtStart(ForkExtra off, string? features) =>
        (off & ForkExtra.UTurnPlanner) == 0 && (FeatureSwitches.Parse(features) & SwitchedFeature.OldUTurn) == 0;

    /// <summary>The official app's switched features that <paramref name="off"/> switches off.</summary>
    public static SwitchedFeature FeaturesOff(ForkExtra off) =>
        (SwitchedFeature)((uint)off & (uint)SwitchedFeature.All);

    /// <summary>
    /// One line for the log and the bug report: "as by default" (every extra on, those off by default off), or the
    /// names of those switched off, and of those off by default switched on.
    /// </summary>
    public static string Describe(ForkExtra off)
    {
        var names = (ForkExtra set) => string.Join(", ", All.Where(x => (set & x.Extra) != 0).Select(x => x.Name));
        var switchedOff = off & ~OffByDefault;
        var switchedOn = OffByDefault & ~off;
        if (switchedOff == ForkExtra.None && switchedOn == ForkExtra.None) return "as by default";
        var parts = new List<string>();
        if (switchedOff != ForkExtra.None) parts.Add("off: " + names(switchedOff));
        if (switchedOn != ForkExtra.None) parts.Add("on: " + names(switchedOn));
        return string.Join("; ", parts);
    }
}
