// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Binary wire codec for the map feed. Replaces SignalR/JSON with compact
// little-endian frames (BinaryWriter is little-endian on every platform; the
// client decodes with DataView littleEndian=true). One frame = [u8 type][payload].
//
// This is the transport's encoder ONLY — it does not change the DTOs the
// projector produces or the JS objects the renderer consumes (transport.js
// decodes back to the same shapes). The seam in REMOTE_WEB_UI_SPLIT.md §Transport.
//
// Geometry points are f32 (sub-cm at field scale, half the bytes); vehicle pose
// E/N stay f64 (live position precision). Coverage cells — the bandwidth hog —
// go out as raw i32 triples (~12 B/cell vs ~30 B as JSON).

using System.Buffers;
using System.Text;

namespace AgOpenWeb.RemoteServer;

public static class WireCodec
{
    public const byte Scene = 1, Tick = 2, CoverageInit = 3, CoverageCells = 4, Status = 5,
        ControlState = 6, Hello = 7, Config = 8, Profiles = 9, Wizard = 10, NtripProfiles = 11,
        FieldOps = 12, AgShare = 13, AppInfo = 14, FieldTools = 15, RecordedPath = 16, Boundary = 17,
        Sound = 18, Pong = 19, CoverageEdge = 20, ViewPrefs = 21, Prompt = 22, Toast = 23, DrivePick = 24, HardwareMessage = 25,
        Vt = 26, VtImage = 27, NtripMountpoints = 28, WebCards = 29, CoverageRuns = 30,
        HandTests = 100, // fork only: kept clear of the numbers the official frames take next
        GpsOut = 101, // fork only: GPS_Out started with the app (GpsOutService)
        AllLines = 102, // fork only: every saved line, for the "show all lines" view
        RestorePoints = 104; // fork only: File › Restore Settings (103 was our own CoverageRuns, now the official 30)

    /// <summary>One-shot alert: tells the client to play sound effect
    /// <paramref name="effectId"/> (the <c>SoundEffect</c> enum value). Pushed
    /// event-driven, not part of the periodic tick.</summary>
    public static byte[] EncodeSound(byte effectId)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Sound);
        w.Write(effectId);
        return ms.ToArray();
    }

    /// <summary>The host's pending confirm/error dialog (#109). Re-sent whenever it
    /// changes and in every client's seed; Kind 0 clears it.</summary>
    public static byte[] EncodePrompt(PromptDto p)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Prompt);
        w.Write(p.Seq);                   // i32
        w.Write((byte)p.Kind);
        WriteStr(w, p.Title);
        WriteStr(w, p.Message);
        WriteStr(w, p.ConfirmLabel);
        WriteStr(w, p.CancelLabel);
        WriteStr(w, p.CheckboxLabel);
        w.Write((byte)(p.CheckboxChecked ? 1 : 0));
        return ms.ToArray();
    }

    /// <summary>One-shot notification text (a refusal or failure, #109). Pushed
    /// event-driven, like <see cref="EncodeSound"/>; not part of the seed.</summary>
    /// <summary>Module hardware message (PGN 221, #110): text, seconds, warning.</summary>
    public static byte[] EncodeHardwareMessage(string text, int seconds, bool warning)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(HardwareMessage);
        WriteStr(w, text);
        w.Write(seconds);
        w.Write((byte)(warning ? 1 : 0));
        return ms.ToArray();
    }

    /// <summary>A virtual terminal message for a VT card: the terminal it is about (0 to 3; 255
    /// for the host's own <c>link</c> state), then one JSON object, relayed as the terminal wrote
    /// it (screen, edit, workingSets, alarms, audio, ...).</summary>
    public static byte[] EncodeVt(int terminal, string json)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Vt);
        w.Write((byte)(terminal is >= 0 and < 255 ? terminal : 255));
        WriteStr(w, json);
        return ms.ToArray();
    }

    /// <summary>A virtual terminal picture: its id, size, and the pixels as RGBA, rows top
    /// first. Sent once, before the first screen that uses it.</summary>
    public static byte[] EncodeVtImage(uint id, int width, int height, ReadOnlySpan<byte> rgba)
    {
        var frame = new byte[13 + rgba.Length];
        frame[0] = VtImage;
        BitConverter.TryWriteBytes(frame.AsSpan(1), id);
        BitConverter.TryWriteBytes(frame.AsSpan(5), width);
        BitConverter.TryWriteBytes(frame.AsSpan(9), height);
        rgba.CopyTo(frame.AsSpan(13));
        return frame;
    }

    public static byte[] EncodeToast(string message)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Toast);
        WriteStr(w, message);
        return ms.ToArray();
    }

    /// <summary>One-shot Drive In pick list (#109): the fields within 0.5 km when Drive
    /// In found more than one (AgOpenGPS FormDrivePicker). Not part of the seed.</summary>
    public static byte[] EncodeDrivePick(IReadOnlyList<FieldEntryDto> fields)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(DrivePick);
        w.Write(fields.Count);
        foreach (var f in fields)
        {
            WriteStr(w, f.Name);
            w.Write(f.DistanceKm);        // f64
            w.Write(f.AreaHa);            // f64
        }
        return ms.ToArray();
    }

    public static byte[] EncodeBoundary(BoundaryDto b)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Boundary);
        w.Write(b.Items.Count);
        foreach (var it in b.Items)
        {
            w.Write(it.Index);            // i32
            WriteStr(w, it.BoundaryType);
            w.Write(it.AreaHa);            // f64 (hectares; the client formats ha/ac)
            w.Write((byte)(it.DriveThru ? 1 : 0));
            w.Write((byte)(it.Hard && it.Low ? 2 : it.Hard ? 1 : 0)); // 0 soft, 1 hard, 2 low: hard too (fork only)
            w.Write((byte)(it.IsInner ? 1 : 0));
            w.Write((byte)it.AtObstacle);  // ObstacleAction
            w.Write((float)it.SizeM);      // f32, metres
            w.Write((float)it.CircleD);    // f32, metres (0: not a circle)
        }
        w.Write(b.SelectedIndex);         // i32
        w.Write((byte)(b.PlayerVisible ? 1 : 0));
        w.Write((byte)(b.IsRecording ? 1 : 0));
        w.Write((byte)(b.IsPaused ? 1 : 0));
        w.Write(b.PointCount);            // i32
        w.Write(b.AreaHa);                // f64
        w.Write(b.OffsetCm);              // f64
        w.Write((byte)(b.DrawRightSide ? 1 : 0));
        w.Write((byte)(b.DrawAtPivot ? 1 : 0));
        w.Write((byte)(b.SectionControlOn ? 1 : 0));
        w.Write(b.RecordingPoints.Count);
        foreach (var v in b.RecordingPoints) w.Write((float)v);
        w.Write((byte)(b.RecordingObstacle ? 1 : 0)); // last: an obstacle, not the field's boundary
        return ms.ToArray();
    }

    public static byte[] EncodeFieldTools(FieldToolsDto f)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(FieldTools);
        w.Write(f.ImportFields.Count);
        foreach (var s in f.ImportFields) WriteStr(w, s);
        return ms.ToArray();
    }

    public static byte[] EncodeRecordedPath(RecordedPathDto r)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(RecordedPath);
        w.Write(r.RecFiles.Count);
        foreach (var s in r.RecFiles) WriteStr(w, s);
        w.Write((byte)(r.IsRecording ? 1 : 0));
        w.Write((byte)(r.IsPlaying ? 1 : 0));
        w.Write((byte)(r.HasUnsaved ? 1 : 0));
        WriteStr(w, r.RecordedPathInfo);
        WriteStr(w, r.ResumeModeLabel);
        WriteStr(w, r.RecordedPathName);
        w.Write(r.RecordingPoints.Count);
        foreach (var v in r.RecordingPoints) w.Write((float)v); // field-local m, f32
        return ms.ToArray();
    }

    public static byte[] EncodeAppInfo(AppInfoDto a)
    {
        // Room for the whole frame from the start: doubled as it grew, the buffer left behind twice the frame at
        // every line logged.
        int room = 4096;
        foreach (var lg in a.Logs) room += lg.Message.Length + 24;
        using var ms = new MemoryStream(room);
        using var w = new BinaryWriter(ms);
        w.Write(AppInfo);
        WriteStr(w, a.Version);
        WriteStr(w, a.GitHash);
        WriteStr(w, a.CurrentLanguage);
        w.Write(a.Languages.Count);
        foreach (var l in a.Languages) { WriteStr(w, l.Code); WriteStr(w, l.Name); }
        w.Write(a.Directories.Count);
        foreach (var d in a.Directories) { WriteStr(w, d.Name); WriteStr(w, d.Path); w.Write((byte)(d.Exists ? 1 : 0)); }
        w.Write(a.Hotkeys.Count);
        foreach (var hk in a.Hotkeys) { WriteStr(w, hk.Action); WriteStr(w, hk.Key); WriteStr(w, hk.Label); }
        w.Write(a.Logs.Count);
        foreach (var lg in a.Logs) { WriteStr(w, lg.Time); w.Write(lg.Level); WriteStr(w, lg.Message); }
        WriteStr(w, a.BugReportStatus);
        WriteStr(w, a.BugReportSendStatus);
        WriteStr(w, a.Platform); // the tail (fork only)
        return ms.ToArray();
    }

    public static byte[] EncodeAgShare(AgShareDto a)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(AgShare);
        WriteStr(w, a.ServerUrl);
        WriteStr(w, a.ApiKey);
        w.Write((byte)(a.Enabled ? 1 : 0));
        WriteStr(w, a.Status);
        w.Write((byte)(a.Busy ? 1 : 0));
        w.Write(a.LocalFields.Count);
        foreach (var f in a.LocalFields) { WriteStr(w, f.Name); w.Write((byte)(f.HasBoundary ? 1 : 0)); }
        w.Write(a.CloudFields.Count);
        foreach (var f in a.CloudFields) { WriteStr(w, f.Id); WriteStr(w, f.Name); w.Write(f.AreaHa); }
        return ms.ToArray();
    }

    public static byte[] EncodeFieldOps(FieldOpsDto f)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(FieldOps);
        w.Write(f.Fields.Count);
        foreach (var e in f.Fields)
        {
            WriteStr(w, e.Name);
            w.Write((byte)(e.HasDistance ? 1 : 0));
            w.Write(e.DistanceKm);   // f64
            w.Write(e.AreaHa);       // f64
        }
        w.Write(f.Jobs.Count);
        foreach (var j in f.Jobs)
        {
            WriteStr(w, j.FieldName);
            WriteStr(w, j.TaskName);
            WriteStr(w, j.WorkType);
            w.Write(j.Status);       // i32
            WriteStr(w, j.LastOpened);
            WriteStr(w, j.Notes);
        }
        w.Write(f.WorkTypeSuggestions.Count);
        foreach (var s in f.WorkTypeSuggestions) WriteStr(w, s);
        w.Write(f.IsoXmlFiles.Count);
        foreach (var s in f.IsoXmlFiles) WriteStr(w, s);
        w.Write(f.KmlFiles.Count);
        foreach (var s in f.KmlFiles) WriteStr(w, s);
        WriteStr(w, f.ActiveFieldName);
        return ms.ToArray();
    }

    // The web cards' bookmarks: [i32 n][ per bookmark: str name, url ], then the last search for pages:
    // [i32 seq] str status, str networks, [i32 n][ per page: str title, url ].
    public static byte[] EncodeWebCards(WebCardsDto d)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(WebCards);
        w.Write(d.Cards.Count);
        foreach (var c in d.Cards) { WriteStr(w, c.Name); WriteStr(w, c.Url); }
        w.Write(d.Scan.Seq);
        WriteStr(w, d.Scan.Status);
        WriteStr(w, d.Scan.Networks);
        w.Write(d.Scan.Pages.Count);
        foreach (var p in d.Scan.Pages) { WriteStr(w, p.Name); WriteStr(w, p.Url); }
        return ms.ToArray();
    }

    /// <summary>The guided hand tests (fork only, <c>HandTestService</c>): one JSON object, the pack, the test
    /// being done and the results, as the service made it. Sent in the seed and again when it changes.</summary>
    public static byte[] EncodeHandTests(string json)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(HandTests);
        WriteStr(w, json);
        return ms.ToArray();
    }

    /// <summary>GPS_Out started with the app (fork only, <c>GpsOutService</c>): one JSON object (on Windows, the path,
    /// start with the app, running, the last thing said). Sent in the seed and again when it changes.</summary>
    public static byte[] EncodeGpsOut(string json)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(GpsOut);
        WriteStr(w, json);
        return ms.ToArray();
    }

    /// <summary>The restore points (fork only, <c>RestorePointService</c>): one JSON object, the installer's setup, the
    /// points and the differences asked for, as the service made it. Sent in the seed and again when it changes.</summary>
    public static byte[] EncodeRestorePoints(string json)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(RestorePoints);
        WriteStr(w, json);
        return ms.ToArray();
    }

    /// <summary>Every saved line (fork only): [i32 n][ per line: i32 index, str name, i32 type, u8 visible, u8 active, points ].
    /// Sent once to every screen when one asks (<c>lines.request</c>).</summary>
    public static byte[] EncodeAllLines(IReadOnlyList<AllLineDto> lines)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(AllLines);
        w.Write(lines.Count);
        foreach (var l in lines)
        {
            w.Write(l.Index);
            WriteStr(w, l.Name);
            w.Write(l.Type);
            w.Write((byte)(l.Visible ? 1 : 0));
            w.Write((byte)(l.Active ? 1 : 0));
            WritePts(w, l.Points);
        }
        return ms.ToArray();
    }

    // The mount points last asked for in the profile editor: [i32 seq] str for, str status,
    // [i32 n][ per mount point: str mount, name, format, systems, country, f32 km (NaN = unknown), u8 needs position ].

    public static byte[] EncodeNtripMountpoints(NtripMountpointsDto d)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(NtripMountpoints);
        w.Write(d.Seq);
        WriteStr(w, d.For);
        WriteStr(w, d.Status);
        w.Write(d.Items.Count);
        foreach (var m in d.Items)
        {
            WriteStr(w, m.Mount);
            WriteStr(w, m.Name);
            WriteStr(w, m.Format);
            WriteStr(w, m.Systems);
            WriteStr(w, m.Country);
            w.Write((float)m.DistanceKm);
            w.Write((byte)(m.NeedsPosition ? 1 : 0));
        }
        return ms.ToArray();
    }

    public static byte[] EncodeNtripProfiles(NtripProfilesDto p)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(NtripProfiles);
        w.Write(p.Profiles.Count);
        foreach (var e in p.Profiles)
        {
            WriteStr(w, e.Id);
            WriteStr(w, e.Name);
            WriteStr(w, e.CasterHost);
            w.Write(e.CasterPort);          // i32
            WriteStr(w, e.MountPoint);
            WriteStr(w, e.Username);
            WriteStr(w, e.Password);
            w.Write((byte)(e.AutoConnectOnFieldLoad ? 1 : 0));
            w.Write((byte)(e.IsDefault ? 1 : 0));
            w.Write(e.AssociatedFields.Count);
            foreach (var f in e.AssociatedFields) WriteStr(w, f);
            // The fallback service (append-only): [u8 present] then str host, i32 port, str mount,
            // str user, str password (masked), u8 auto-switch, i32 failed attempts before switching.
            var fb = e.Fallback;
            w.Write((byte)(fb != null ? 1 : 0));
            if (fb != null)
            {
                WriteStr(w, fb.CasterHost);
                w.Write(fb.CasterPort);
                WriteStr(w, fb.MountPoint);
                WriteStr(w, fb.Username);
                WriteStr(w, fb.Password);
                w.Write((byte)(fb.AutoSwitch ? 1 : 0));
                w.Write(fb.SwitchAfterFailures);
            }
        }
        w.Write(p.AvailableFields.Count);
        foreach (var f in p.AvailableFields) WriteStr(w, f);
        return ms.ToArray();
    }

    public static byte[] EncodeProfiles(ProfilesDto p)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Profiles);
        WriteStr(w, p.ActiveVehicle);
        WriteStr(w, p.ActiveTool);
        w.Write(p.Vehicles.Count);
        foreach (var e in p.Vehicles) { WriteStr(w, e.Name); WriteStr(w, e.Preview); }
        w.Write(p.Tools.Count);
        foreach (var e in p.Tools) { WriteStr(w, e.Name); WriteStr(w, e.Preview); }
        return ms.ToArray();
    }

    public static byte[] EncodeConfig(ConfigDto c)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Config);
        var v = c.Vehicle;
        WriteStr(w, v.Name);
        w.Write(v.Type);               // i32
        w.Write(v.HitchType);          // i32
        w.Write(v.HitchLength);        // f64
        w.Write(v.ThreePointHitchLength);
        w.Write(v.FrontHitchLength);
        w.Write(v.Wheelbase);
        w.Write(v.TrackWidth);
        w.Write(v.AntennaPivot);
        w.Write(v.AntennaHeight);
        w.Write(v.AntennaOffset);
        w.Write(v.ImuPivot);
        w.Write(v.ImuHeight);
        w.Write(v.ImuOffset);
        w.Write(v.Color);              // i32, 0xRRGGBB (fork only)
        w.Write(v.DualWheels);         // i32, 0 single, 1 drive axle, 2 both (fork only)
        WriteStr(w, v.FrontTyre);      // the vehicle's tyres as written on them, "" the picture's: front and rear (a
        WriteStr(w, v.RearTyre);       // combine's drive and steering wheels, an articulated tractor's halves; fork only)
        w.Write(v.CabWidth);           // f64 x3: a tractor's cab roof, width, length, back edge (m; fork only)
        w.Write(v.CabLength);
        w.Write(v.CabBack);
        var g = c.Gps;
        w.Write((byte)(g.IsDualGps ? 1 : 0));
        w.Write(g.DualHeadingOffset);  // f64
        w.Write(g.DualReverseDistance);
        w.Write((byte)(g.AutoDualFix ? 1 : 0));
        w.Write(g.DualSwitchSpeed);
        w.Write(g.MinGpsStep);
        w.Write(g.FixToFixDistance);
        w.Write(g.HeadingFusionWeight);
        w.Write((byte)(g.ReverseDetection ? 1 : 0));
        w.Write((byte)(g.RtkLostAlarm ? 1 : 0));
        w.Write(g.RtkLostAction);      // i32
        w.Write((byte)(g.RtkHold ? 1 : 0)); // fork only
        var r = c.Roll;
        w.Write(r.RollZero);           // f64
        w.Write(r.RollFilter);
        w.Write((byte)(r.IsRollInvert ? 1 : 0));
        // Tool/Implement tab.
        var t = c.Tool;
        w.Write(t.Type);               // i32
        w.Write(t.HitchType);
        w.Write(t.WorkingPointFromHitch); // f64
        w.Write(t.TrailingHitchLength);
        w.Write(t.TankTrailingHitchLength);
        w.Write(t.Length);
        w.Write(t.LookAheadOn);
        w.Write(t.LookAheadOff);
        w.Write(t.TurnOffDelay);
        w.Write(t.Offset);
        w.Write(t.Overlap);
        w.Write(t.TrailingToolToPivotLength);
        w.Write((byte)(t.IsSectionsNotZones ? 1 : 0));
        w.Write(t.NumSections);        // i32
        w.Write(t.DefaultSectionWidth);// f64
        w.Write(t.SectionWidths.Count);
        foreach (var sw in t.SectionWidths) w.Write(sw); // f64
        w.Write(t.Zones);              // i32
        w.Write(t.ZoneRanges.Count);
        foreach (var z in t.ZoneRanges) w.Write(z);      // i32
        w.Write((byte)(t.IsMultiColoredSections ? 1 : 0));
        w.Write(t.SectionColors.Count);
        foreach (var col in t.SectionColors) w.Write(col); // i32 (0xRRGGBB)
        w.Write(t.SingleCoverageColor);// i32
        w.Write((byte)(t.IsSectionOffWhenOut ? 1 : 0));
        w.Write((byte)(t.IsHeadlandSectionControl ? 1 : 0));
        w.Write(t.MinCoverage);        // i32
        w.Write(t.SlowSpeedCutoff);    // f64
        w.Write(t.CoverageMargin);
        w.Write((byte)(t.IsWorkSwitchEnabled ? 1 : 0));
        w.Write((byte)(t.IsWorkSwitchActiveLow ? 1 : 0));
        w.Write((byte)(t.IsWorkSwitchManualSections ? 1 : 0));
        w.Write((byte)(t.IsSteerSwitchEnabled ? 1 : 0));
        w.Write((byte)(t.IsSteerSwitchManualSections ? 1 : 0));
        w.Write(t.TotalWidth);         // f64
        w.Write(t.Picture);            // i32, the implement's picture on the map (fork only)
        w.Write(t.PictureColor);       // i32, its colour 0xRRGGBB (fork only)
        w.Write(t.PaintedArea);        // i32, how the painted area looks with it (PaintedAreaLook; fork only)
        w.Write((byte)(t.PassesOverLow ? 1 : 0)); // u8, passes over low obstacles, a ditch (fork only)
        w.Write(t.TrailingMaxAngle);   // f64, a trailed implement's largest angle to the tractor, degrees; 0 none (fork only)
        // U-Turn tab.
        var u = c.Uturn;
        w.Write(u.Style);              // i32
        w.Write(u.Extension);          // f64
        w.Write(u.Smoothing);          // i32
        w.Write(u.Radius);             // f64
        w.Write(u.DistanceFromBoundary);
        w.Write(u.MaxTurnLength);      // f64
        w.Write(u.GoAroundRadius);     // f64
        w.Write(u.GoAroundMargin);     // f64
        w.Write(u.CrossGap);           // f64
        w.Write(u.EntryMode);          // i32 — fork only
        w.Write(u.EntryStraight);      // f64
        w.Write((byte)(u.ForFrontTool ? 1 : 0)); // u8 — fork only
        w.Write((byte)(u.ForTrailedTool ? (u.TrailedOpen ? 2 : 1) : 0)); // u8 — fork only: 0 the tractor, 1 the exit swung wide, 2 the whole turn sized for the implement
        w.Write((byte)u.DeadEndWay);   // u8 — fork only: the way through the headland at a dead end, 0 off, 1 ask, 2 drive
        w.Write((byte)(u.Teardrop ? 1 : 0)); // u8 — fork only: the teardrop where an obstacle stops the pass
        w.Write((byte)(u.NearCrop ? 1 : 0)); // u8 — fork only: U-turns at the field's edge moved towards the crop
        // Tram tab.
        var tr = c.Tram;
        w.Write(tr.Passes);            // i32
        w.Write((byte)(tr.Display ? 1 : 0));
        w.Write(tr.Line);              // i32
        w.Write(tr.Width);             // f64 — tram width, m (#110)
        w.Write((byte)(tr.OuterInverted ? 1 : 0)); // #451 — swap outer/inner
        // Machine Control tab.
        var m = c.Machine;
        w.Write((byte)(m.HydraulicLiftEnabled ? 1 : 0));
        w.Write(m.RaiseTime);          // i32
        w.Write(m.LookAhead);          // f64
        w.Write(m.LowerTime);          // i32
        w.Write((byte)(m.InvertRelay ? 1 : 0));
        w.Write(m.User1); w.Write(m.User2); w.Write(m.User3); w.Write(m.User4); // i32
        w.Write(m.PinAssignments.Count);
        foreach (var p in m.PinAssignments) w.Write(p);  // i32 (PinFunction)
        // Screen & Alerts (Display) tab.
        var d = c.Display;
        void DB(bool b) => w.Write((byte)(b ? 1 : 0));
        DB(d.GridVisible); DB(d.FieldTextureVisible); DB(d.FieldTextureMoveable); DB(d.SvennArrowVisible);
        DB(d.HeadlandDistanceVisible); DB(d.LineSmoothEnabled); DB(d.AutoDayNight); DB(d.HardwareMessagesEnabled);
        DB(d.ExtraGuidelines);
        w.Write(d.ExtraGuidelinesCount); // i32
        WriteStr(w, d.ResolutionLabel);
        DB(d.UTurnButtonVisible); DB(d.LateralButtonVisible);
        DB(d.AutoSteerSound); DB(d.UTurnSound); DB(d.HydraulicSound); DB(d.SectionsSound);
        DB(d.KeyboardEnabled); DB(d.StartFullscreen); DB(d.ElevationLogEnabled);
        w.Write(d.DisplayResolutionMultiplier); // f64 — web imagery LOD (quality)
        DB(d.IsDayMode); // day/night theme — web switches its full palette + map colours
        w.Write(d.UiScale); // i32 — UI size, percent
        DB(d.ImageryVisible); // the field's aerial imagery on the map (#500)
        DB(d.RollingWheels); // the tyres' tread turns as the wheels roll (fork only)

        // AutoSteer config tab (full 9-tab surface). Append-only; field order mirrors
        // AutoSteerConfigDto exactly so transport.js decodes it positionally.
        var a = c.AutoSteer;
        // Tab 1 — Pure Pursuit / Stanley
        w.Write(a.SteerResponseHold); w.Write(a.IntegralGain); DB(a.IsStanleyMode);
        w.Write(a.StanleyAggressiveness); w.Write(a.StanleyOvershootReduction);
        // Tab 2 — Steering Sensor
        w.Write(a.WasOffset); w.Write(a.CountsPerDegree); w.Write(a.Ackermann); w.Write(a.MaxSteerAngle);
        // Tab 3 — Deadzone / Timing
        w.Write(a.DeadzoneHeading); w.Write(a.DeadzoneDelay); w.Write(a.SpeedFactor); w.Write(a.AcquireFactor);
        // Tab 4 — Gain / PWM
        w.Write(a.ProportionalGain); w.Write(a.MaxPwm); w.Write(a.MinPwm);
        // Tab 5 — Turn Sensors
        DB(a.TurnSensorEnabled); DB(a.PressureSensorEnabled); DB(a.CurrentSensorEnabled);
        w.Write(a.TurnSensorCounts); w.Write(a.PressureTripPoint); w.Write(a.CurrentTripPoint);
        // Tab 6 — Hardware Config
        DB(a.DanfossEnabled); DB(a.InvertWas); DB(a.InvertMotor); DB(a.InvertRelays);
        w.Write(a.MotorDriver); w.Write(a.AdConverter); w.Write(a.ImuAxisSwap); w.Write(a.ExternalEnable);
        // Tab 7 — Algorithm
        w.Write(a.UTurnCompensation); w.Write(a.SideHillCompensation); DB(a.SteerInReverse);
        // Tab 8 — Speed Limits
        DB(a.ManualTurnsEnabled); w.Write(a.ManualTurnsSpeed); w.Write(a.MinSteerSpeed); w.Write(a.MaxSteerSpeed);
        // Tab 9 — Display
        w.Write(a.LineWidth); w.Write(a.NudgeDistance); w.Write(a.NextGuidanceTime); w.Write(a.CmPerPixel);
        DB(a.LightbarEnabled); DB(a.SteerBarEnabled); DB(a.GuidanceBarOn);
        w.Write(a.RefNudgeDistance); // i32 — Ref Nudge panel step, cm
        // Fork: the left / right balance, i32 each (PGN 251 bytes 10 and 11).
        w.Write(a.SideBalance); w.Write(a.SideMinExtra);
        // Fork: how fast the steering turns the wheels, °/s (f64; 0 = not measured).
        w.Write(a.WheelSpeedDegS);
        // Fork: the extras switched off on the Fork Extras page (ForkExtra bits, i32), then the buttons hidden on the
        // Bar Buttons page (BarButton bits, i32).
        w.Write((int)c.ForkExtrasOff);
        w.Write((int)c.BarButtonsHidden);
        // The frame's tail (fork only), as the Status frame's: a setting added from 5 Dec 2026 on goes here, last,
        // whatever part it belongs to, and the page reads each only when the frame has it. In its own part, every
        // field after it was misread by a page from before it (Sourcery on fork #568).
        // i32: how solid the field card's background is, percent (DisplayConfigDto.FieldCardOpacity).
        w.Write(d.FieldCardOpacity);
        // f64: the implement's own steer angle in work, degrees (ToolConfigDto.SteerTrimInWork).
        w.Write(c.Tool.SteerTrimInWork);
        // Machine pictures users imported (fork only): the vehicle's and the tool's choice (str each, a pack's id or ""),
        // then the packs (i32 count; each: str id, name, author, licence; u8 kind; f32 pixels per metre, Ax, Ay, Bx, By,
        // work width; i32 width, height: MachinePictureDto).
        WriteStr(w, c.Vehicle.ImportedPicture);
        WriteStr(w, c.Tool.ImportedPicture);
        var pictures = c.MachinePictures ?? Array.Empty<MachinePictureDto>();
        w.Write(pictures.Count);
        foreach (var p in pictures)
        {
            WriteStr(w, p.Id); WriteStr(w, p.Name); WriteStr(w, p.Author); WriteStr(w, p.Licence);
            w.Write((byte)p.Kind);
            w.Write((float)p.PixelsPerMetre);
            w.Write((float)p.Ax); w.Write((float)p.Ay); w.Write((float)p.Bx); w.Write((float)p.By);
            w.Write((float)p.WorkWidth);
            w.Write(p.Width); w.Write(p.Height);
        }
        // The XTE display filter (fork only; the light bar's number only): its minimum deviation, cm, and its deviation
        // duration, s (f64 each, AutoSteerConfigDto.XteFilterMinCm / XteFilterSeconds).
        w.Write(a.XteFilterMinCm);
        w.Write(a.XteFilterSeconds);
        // The tram passes highlighted on the map (fork only): on (u8) and the first of them, 1 = 1R (i32;
        // TramConfigDto.HighlightPasses / HighlightFirstPass).
        w.Write((byte)(c.Tram.HighlightPasses ? 1 : 0));
        w.Write(c.Tram.HighlightFirstPass);
        // The quick buttons on the bottom bar, picked on the Bar Buttons page (fork only): QuickButton bits (i32).
        w.Write((int)c.QuickButtons);
        // SureTrack rows (from GeminiSteer): nearest-row capture (u8, f64, f64), then the implement's rows as its
        // sections give them: count (i32), spacing, lateral and fore-aft offset (f64 each). The page reads them only when
        // the frame has them.
        DB(a.IsAutoSelectRowEnabled);
        w.Write(a.RowCaptureDistance);
        w.Write(a.RowCaptureHeadingDegrees);
        w.Write(a.SureTrackRowCount);
        w.Write(a.SureTrackRowSpacing);
        w.Write(a.SureTrackRowLateralOffset);
        w.Write(a.SureTrackRowLongitudinalOffset);
        // SureTrack cross-width guidance: alignment mode (i32: 0 auto, 1 between rows, 2 on a row), avoid the guess rows
        // (u8), the phase shift in rows (i32) and show the guess rows (u8).
        w.Write(a.SureTrackAlignmentMode);
        DB(a.SureTrackAvoidGuessRows);
        w.Write(a.SureTrackRowPhaseShift);
        DB(a.SureTrackShowGuessRows);
        // The crop rows in each section (i32, Tool > Sections). Last in the frame.
        w.Write(c.Tool.RowsPerSection);
        return ms.ToArray();
    }

    public static byte[] EncodeWizard(WizardDto w)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(Wizard);
        bw.Write(w.StepIndex);          // i32
        bw.Write(w.TotalSteps);
        WriteStr(bw, w.StepKind);
        WriteStr(bw, w.Title);
        WriteStr(bw, w.Description);
        void B(bool b) => bw.Write((byte)(b ? 1 : 0));
        B(w.CanBack); B(w.CanNext); B(w.CanSkip); B(w.IsLast);
        WriteStr(bw, w.Validation);
        bw.Write((float)w.StatusWas);
        bw.Write((float)w.StatusRoll);
        WriteStr(bw, w.StatusGps);
        bw.Write((float)w.StatusSpeed);
        bw.Write(w.StatusPwm);          // i32
        B(w.StatusConnected);
        bw.Write(w.HardwareLevel);      // i32
        bw.Write((float)w.LiveAngle);
        bw.Write((float)w.LiveRoll);
        bw.Write((float)w.LiveError);
        WriteStr(bw, w.TestPhase);
        WriteStr(bw, w.TestResult);
        bw.Write((float)w.TestProgress);
        B(w.TestActive);
        B(w.RtkFixed);
        WriteStr(bw, w.FixLabel);
        bw.Write((float)w.Diameter);
        WriteStr(bw, w.RecordHint);
        B(w.CanRecord);
        bw.Write(w.TestStage);          // i32
        bw.Write((float)w.TestChoice);
        B(w.Closed);
        // the frame's tail (fork only): the Roll step's zero by turning round, a byte 1 and its fields, written only on
        // that step (so Closed stays the last byte of every other frame); the page reads it only when the frame has it.
        // A field added after it writes the byte 0 when there is none.
        if (w.RollTurn is { } t)
        {
            B(true);
            bw.Write(t.Step);
            bw.Write((float)t.FirstDeg);
            bw.Write((float)t.SecondsLeft);
            bw.Write(t.Checks);
            bw.Write((float)t.OffRoundDeg);
            bw.Write((float)t.AcrossM);
            bw.Write((float)t.AlongM);
        }
        return ms.ToArray();
    }

    public static byte[] EncodeScene(SceneDto s)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Scene);
        w.Write(s.Version);          // i64
        w.Write(s.OriginLat);        // f64
        w.Write(s.OriginLon);        // f64
        w.Write((byte)(s.HasField ? 1 : 0));
        WriteStr(w, s.FieldName);

        w.Write(s.Boundaries.Count);
        for (int i = 0; i < s.Boundaries.Count; i++)
        {
            w.Write(i < s.BoundaryKind.Count ? s.BoundaryKind[i] : (byte)0);
            WritePts(w, s.Boundaries[i]);
        }

        w.Write(s.Tracks.Count);
        foreach (var t in s.Tracks)
        {
            WriteStr(w, t.Id);
            WriteStr(w, t.Name);
            w.Write(t.Type);         // i32
            WritePts(w, t.Points);
        }

        WriteOptPts(w, s.Headland);
        WriteOptPts(w, s.GuidanceLine);

        w.Write(s.ToolSections.Count);
        foreach (var sec in s.ToolSections) { w.Write((float)sec.Left); w.Write((float)sec.Right); }

        WriteOptPts(w, s.UTurnPath);
        WriteOptPts(w, s.NextTrack);

        w.Write(s.Flags.Count);
        foreach (var fl in s.Flags) { w.Write((float)fl.E); w.Write((float)fl.N); WriteStr(w, fl.ColorHex); WriteStr(w, fl.Name); }

        if (s.Imagery is { } im)
        {
            w.Write((byte)1);
            w.Write(im.MinE); w.Write(im.MinN); w.Write(im.MaxE); w.Write(im.MaxN);
            w.Write(im.Version);
        }
        else w.Write((byte)0);

        // Tracks-manager list (ALL tracks incl. hidden) — appended at the end of the
        // Scene frame per the wire rule. No points; index maps back to the field list.
        w.Write(s.TrackList.Count);
        foreach (var ti in s.TrackList)
        {
            w.Write(ti.Index);
            WriteStr(w, ti.Name);
            WriteStr(w, ti.Type); // display label (Line/Curve/Path/Contour)
            w.Write((byte)(ti.Active ? 1 : 0));
            w.Write((byte)(ti.Visible ? 1 : 0));
        }

        // Field Builder Headland-tab segment list — appended at the end of the Scene frame
        // per the wire rule. No points; index maps back to the VM's HeadlandSegments list.
        w.Write(s.HeadlandSegs.Count);
        foreach (var hs in s.HeadlandSegs)
        {
            w.Write(hs.Index);
            WriteStr(w, hs.Name);
            WriteStr(w, hs.Type); // Line / Curve / Boundary / AlongPasses
            w.Write(hs.Offset);   // f64, metres
            w.Write((byte)(hs.Effective ? 1 : 0));
            WritePts(w, hs.EditLine); // offset line + overshoots, for the on-map editor view
            w.Write((float)hs.EndA.E); w.Write((float)hs.EndA.N); // boundary drag handles
            w.Write((float)hs.EndB.E); w.Write((float)hs.EndB.N);
            w.Write(hs.Sides);    // f64, metres: AlongPasses' side distance, else 0
        }

        // Field Builder Tram-tab systems + generated tram lines (appended at the end).
        w.Write(s.TramSystems.Count);
        foreach (var ts in s.TramSystems)
        {
            w.Write(ts.Index);
            WriteStr(w, ts.Name);
            WriteStr(w, ts.RefLabel);
            w.Write(ts.Width);     // f64
            w.Write(ts.Mode);      // i32
            w.Write(ts.Offset);    // f64
            w.Write(ts.Direction); // i32
            w.Write(ts.PassCount); // i32
            w.Write((byte)(ts.Enabled ? 1 : 0));
            w.Write((byte)(ts.IsBoundary ? 1 : 0));
        }
        w.Write(s.TramLines.Count);
        foreach (var line in s.TramLines) WritePts(w, line);
        w.Write(s.RecordedPaths.Count);                           // #110
        foreach (var line in s.RecordedPaths) WritePts(w, line);
        w.Write(s.ContourStrips.Count);
        foreach (var line in s.ContourStrips) WritePts(w, line);
        WriteOptPts(w, s.ContourRef);
        w.Write((byte)(s.ContourLocked ? 1 : 0));
        w.Write(s.GuideLines.Count);                              // #450
        foreach (var line in s.GuideLines) WritePts(w, line);
        WriteOptPts(w, s.ToolPass);
        w.Write((byte)(s.HeadlandCanUndo ? 1 : 0));               // #978
        WriteOptPts(w, s.EntryPath);                             // fork only
        WriteStr(w, s.EntryOffer);                               // "" = driven (or none)
        WriteOptPts(w, s.AreaSelection);                         // fork only
        // The tram passes highlighted near the pass shown (fork only): i32 count and each line's points, whether the pass
        // shown is one (u8) and one pass in how many is (i32).
        var tram = s.TramPasses ?? Array.Empty<IReadOnlyList<Vec2Dto>>();
        w.Write(tram.Count);
        foreach (var line in tram) WritePts(w, line);
        w.Write((byte)(s.OnTramPass ? 1 : 0));
        w.Write(s.TramEvery);
        // SureTrack rows (from GeminiSteer), last: the visible finite row paths (i32 count, each its points), whether a
        // source pass is being recorded (u8), then the row set of each entry of the track list, in its order (i32
        // count, then str id and str name each; "" for a track in no row set).
        var rows = s.RowPaths;
        w.Write(rows?.Count ?? 0);
        if (rows != null)
            foreach (var line in rows) WritePts(w, line);
        w.Write((byte)(s.IsSureTrackRecording ? 1 : 0));
        var listed = s.TrackList ?? Array.Empty<TrackInfoDto>();
        w.Write(listed.Count);
        foreach (var ti in listed)
        {
            WriteStr(w, ti.RowSetId ?? "");
            WriteStr(w, ti.RowSetName ?? "");
        }
        // SureTrack cross-width guidance: the active row set (str, "" off), the passes made from it (i32) and the one
        // steered (i32, 1-based, 0 none), the passes not steered (i32 count, each its points), the guess-row seams
        // (the same), then the row sets of the field (i32 count; str id, str name, i32 rows, i32 source passes,
        // f64 spacing each).
        WriteStr(w, s.SureTrackActiveRowSetId ?? "");
        w.Write(s.SureTrackPassCount);
        w.Write(s.SureTrackActivePassNumber);
        var apPasses = s.SureTrackPasses ?? Array.Empty<IReadOnlyList<Vec2Dto>>();
        w.Write(apPasses.Count);
        foreach (var line in apPasses) WritePts(w, line);
        var guess = s.GuessRowLines ?? Array.Empty<IReadOnlyList<Vec2Dto>>();
        w.Write(guess.Count);
        foreach (var line in guess) WritePts(w, line);
        var sets = s.RowSets ?? Array.Empty<RowSetSummaryDto>();
        w.Write(sets.Count);
        foreach (var rs in sets)
        {
            WriteStr(w, rs.Id);
            WriteStr(w, rs.Name);
            w.Write(rs.RowCount);
            w.Write(rs.SourcePassCount);
            w.Write(rs.SpacingMeters);
        }

        return ms.ToArray();
    }

    public static byte[] EncodeTick(TickDto t)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Tick);
        w.Write(t.SceneVersion);     // i64
        w.Write(t.Pose.E);           // f64
        w.Write(t.Pose.N);           // f64
        w.Write((float)t.Pose.Heading);
        w.Write((float)t.Pose.Speed);
        w.Write((byte)t.Fix);
        w.Write(t.Sections.Length);
        foreach (var st in t.Sections) w.Write(st); // already a 0/1/2 display-state byte
        w.Write((float)t.CrossTrackError);
        w.Write((byte)(t.GuidanceActive ? 1 : 0));
        WriteStr(w, t.LineLabel);
        WriteStr(w, t.ActiveTrackName ?? ""); // empty string == null on the client
        w.Write(t.ToolE);            // f64
        w.Write(t.ToolN);            // f64
        w.Write((float)t.ToolHeading);
        w.Write((byte)(t.ToolReady ? 1 : 0));
        // Operational state (right-nav toolbar).
        w.Write((byte)(t.IsAutoSteerEngaged ? 1 : 0));
        w.Write((byte)(t.AutoSteerAvailable ? 1 : 0));
        w.Write((byte)(t.IsContourMode ? 1 : 0));
        w.Write((byte)(t.IsSectionAutoMaster ? 1 : 0));
        w.Write((byte)(t.IsSectionManualAll ? 1 : 0));
        w.Write((byte)(t.IsYouTurnEnabled ? 1 : 0));
        w.Write((byte)(t.TurnIsLeft ? 1 : 0));
        w.Write((float)t.DistanceToTrigger);
        w.Write((byte)(t.IsActiveTrackClosed ? 1 : 0));
        w.Write((float)t.Roll);
        // Bottom-nav field-tools (Phase 8).
        w.Write((byte)(t.HeadlandOn ? 1 : 0));
        w.Write((byte)(t.SectionInHeadland ? 1 : 0));
        w.Write((byte)(t.AutoTrack ? 1 : 0));
        w.Write((byte)t.SkipRows);
        w.Write((byte)t.SkipMode); // #111 — skip mode 0/1/2
        w.Write((byte)t.TramMode);
        // Headland-distance HUD.
        w.Write((float)t.HeadlandProximityDistance);
        w.Write((byte)(t.HeadlandProximityWarning ? 1 : 0));
        // Steer-bar value (steer-angle error).
        w.Write((float)t.SteerAngleError);
        // Diagnostic-chart scalars (Tools panel charts).
        w.Write((float)t.ChartSetSteer);
        w.Write((float)t.ChartActualSteer);
        w.Write((float)t.ChartPwm);
        w.Write((float)t.ChartImuHeading);
        // Hitch pivot (implement hitch line).
        w.Write(t.HitchE);           // f64
        w.Write(t.HitchN);           // f64
        w.Write((float)t.VehicleSteerAngle); // front-wheel sprite angle (deg)
        w.Write(t.HostMs);           // f64 — host monotonic build time (client interp timeline)
        w.Write((byte)(t.IsYouTurnExecuting ? 1 : 0)); // #50 — mid-turn gate for on-screen buttons
        w.Write(t.PassNumber);       // i32 — guidance pass offset (0 = on reference)
        w.Write((float)t.NudgeOffset); // f32 — driver-relative nudge (m, +right) — #93 readout
        w.Write((float)t.RefNudgeMoved); // f32 — Ref Nudge panel total (m, +right) — #489
        w.Write((byte)(t.RefNudgePending ? 1 : 0)); // unsaved reference move
        w.Write((byte)(t.SmoothOpen ? 1 : 0)); // Smooth Curve panel open (#929)
        w.Write((byte)t.SmoothCount);          // u8 — its amount, 0..100
        w.Write((byte)(t.HasGoal ? 1 : 0)); // #95 — PP goal marker
        w.Write(t.GoalE);            // f64
        w.Write(t.GoalN);            // f64
        w.Write((byte)(t.IsReverse ? 1 : 0)); // #125 — reversing
        w.Write((byte)(t.ModuleNotSteering ? 1 : 0)); // #126 — engaged but module not steering
        w.Write((float)t.ChartGpsHeading); // f32 — heading chart GPS fix-to-fix (#111)
        w.Write((byte)t.TramLights);  // #451 — tram lights bits
        w.Write((byte)(t.IsOutOfBounds ? 1 : 0)); // #494 — pivot outside the field
        w.Write((byte)t.ContourAhead);   // contour: 0 clear, 1 the line turns back, 2 runs over sprayed ground, 3 ends
        w.Write((float)t.ContourAheadM); // f32 — how far ahead along the line (m)
        // The real implement from its own GPS (fork only): u8 ready (0 none, 1 paired and RTK fixed, 2 nearest fix or RTK
        // float, drawn pale; no pose without RTK), then always
        // f32 across, along (m), heading diff (deg), antenna across, along (m), age (s).
        var ip = t.ImplementPose;
        w.Write((byte)(ip?.Ready ?? 0));
        w.Write((float)(ip?.AcrossM ?? 0));
        w.Write((float)(ip?.AlongM ?? 0));
        w.Write((float)(ip?.HeadingDiffDeg ?? 0));
        w.Write((float)(ip?.AntennaAcrossM ?? 0));
        w.Write((float)(ip?.AntennaAlongM ?? 0));
        w.Write((float)(ip?.AgeS ?? 0));
        // ... then its roll for the roll gauge (f32, deg, + right side down; NaN while it is not heard), with no pose
        // too. The Tick's tail: a new field goes after it, and the page reads each only when the frame has it.
        w.Write((float)t.ImplementRollDeg);
        // f32, f32 (fork only, after the implement part; a page reads them only when the frame has them): a
        // tow-between tool's hitch on the cart against the model's working centre, across and along (m); NaN otherwise.
        w.Write((float)(ip?.HitchAcrossM ?? double.NaN));
        w.Write((float)(ip?.HitchAlongM ?? double.NaN));
        return ms.ToArray();
    }

    public static byte[] EncodeStatus(StatusDto s)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Status);
        w.Write(s.FixQuality);       // i32
        WriteStr(w, s.FixQualityText);
        w.Write((float)s.Age);
        w.Write(s.SatelliteCount);   // i32
        w.Write((byte)(s.IsMetric ? 1 : 0));
        w.Write((byte)(s.GpsOk ? 1 : 0));
        w.Write((byte)(s.ImuOk ? 1 : 0));
        w.Write((byte)(s.AutoSteerOk ? 1 : 0));
        w.Write((byte)(s.MachineOk ? 1 : 0));
        WriteStr(w, s.ImuIp);
        WriteStr(w, s.AutoSteerIp);
        WriteStr(w, s.MachineIp);
        w.Write((byte)(s.GpsConfigured ? 1 : 0));
        w.Write((byte)(s.ImuConfigured ? 1 : 0));
        w.Write((byte)(s.AutoSteerConfigured ? 1 : 0));
        w.Write((byte)(s.MachineConfigured ? 1 : 0));
        WriteStr(w, s.JobName);
        w.Write(s.WorkedAreaSqM);     // f64
        // GPS-detail card (Phase 5).
        w.Write(s.Latitude);          // f64
        w.Write(s.Longitude);         // f64
        w.Write((float)s.Altitude);
        w.Write((float)s.Hdop);
        // Simulator panel (Phase 6).
        w.Write((byte)(s.SimEnabled ? 1 : 0));
        w.Write((float)s.SimSpeedKph);
        w.Write((float)s.SimSteerAngle);
        w.Write((byte)(s.Sim10x ? 1 : 0));
        // AutoSteer live telemetry (Phase 9 AutoSteer panel).
        w.Write((float)s.ActualSteerAngle);
        w.Write((float)s.SensorPercent);
        w.Write((float)s.SetSteerAngle);
        w.Write((float)s.FreeDriveAngle);
        w.Write((byte)(s.SteerFreeDrive ? 1 : 0));
        // Smart-WAS calibration snapshot.
        w.Write((byte)(s.SmartWasCollecting ? 1 : 0));
        w.Write(s.SmartWasSamples);          // i32
        w.Write((float)s.SmartWasMean);
        w.Write((float)s.SmartWasMedian);
        w.Write((float)s.SmartWasStdDev);
        w.Write((float)s.SmartWasOffsetDeg);
        w.Write((float)s.SmartWasConfidence);
        w.Write((byte)(s.SmartWasValid ? 1 : 0));
        // Network IO panel (append-only).
        WriteStr(w, s.GpsIp);
        WriteStr(w, s.ModuleSubnet);
        WriteStr(w, s.HostIps);
        w.Write((byte)(s.NtripConnected ? 1 : 0));
        WriteStr(w, s.NtripStatus);
        w.Write(s.NtripBytes);          // f64 (raw bytes; client formats KB)
        WriteStr(w, s.NtripDestination);
        w.Write((byte)(s.NtripUnicast ? 1 : 0));
        w.Write((byte)(s.RtcmBroadcast ? 1 : 0));
        w.Write((byte)(s.NtripEnabled ? 1 : 0));
        WriteStr(w, s.NtripTestStatus);
        w.Write((byte)(s.SimPanelVisible ? 1 : 0));
        // Field Tools — Offset Fix drift (meters).
        w.Write((float)s.DriftEasting);
        w.Write((float)s.DriftNorthing);
        // Unsaved-coverage guard prompt (append-only).
        w.Write((byte)(s.UnsavedCoveragePrompt ? 1 : 0));
        // Dev diagnostics row (append-only): overlay gate + host control-loop latency.
        w.Write((byte)(s.DevOverlay ? 1 : 0));
        w.Write((float)s.GpsToPgnLatencyMs);
        // GPS source (append-only, #157): sentence type + Dual-without-dual-heading flag.
        WriteStr(w, s.GpsSentence);
        w.Write((byte)(s.DualHeadingMissing ? 1 : 0));
        // NTRIP RTCM stream (append-only, RTCM plan Phase 5): [u8 present] then totals and
        // [i32 n][ per type: i32 type, i32 count, f32 every s (NaN = once), f32 last s ].
        var rtcm = s.NtripRtcm;
        w.Write((byte)(rtcm != null ? 1 : 0));
        if (rtcm != null)
        {
            w.Write((float)rtcm.SessionSeconds);
            w.Write((int)Math.Min(rtcm.Messages, int.MaxValue));
            w.Write((int)Math.Min(rtcm.ChecksumFailures, int.MaxValue));
            w.Write((int)Math.Min(rtcm.BytesSkipped, int.MaxValue));
            w.Write((int)Math.Min(rtcm.NotSent, int.MaxValue));
            w.Write((byte)(rtcm.Unframed ? 1 : 0));
            w.Write(rtcm.Types.Count);
            foreach (var t in rtcm.Types)
            {
                w.Write(t.Type);
                w.Write((int)Math.Min(t.Count, int.MaxValue));
                w.Write((float)t.EverySeconds);
                w.Write((float)t.LastSeconds);
            }
        }
        // System Data card (append-only): [u8 present] then f32 pitch, yaw rate, IMU / dual /
        // fix-to-fix heading (NaN = none), rate Hz; i32 missed, rejected;
        // [u8 n][ per sentence: str type, str text, f32 age s ].
        var sd = s.SystemData;
        w.Write((byte)(sd != null ? 1 : 0));
        if (sd != null)
        {
            w.Write((float)sd.Pitch);
            w.Write((float)sd.YawRate);
            w.Write((float)sd.ImuHeading);
            w.Write((float)sd.DualHeading);
            w.Write((float)sd.FixToFixHeading);
            w.Write((float)sd.RateHz);
            w.Write((int)Math.Min(sd.Missed, int.MaxValue));
            w.Write((int)Math.Min(sd.Rejected, int.MaxValue));
            w.Write((byte)Math.Min(sd.Sentences.Count, 255));
            for (int i = 0; i < sd.Sentences.Count && i < 255; i++)
            {
                WriteStr(w, sd.Sentences[i].Type);
                WriteStr(w, sd.Sentences[i].Text);
                w.Write((float)sd.Sentences[i].AgeSeconds);
            }
            // Ingest counters and the source: i32 bad checksum, unknown sentence, lines joined
            // across datagrams, bytes dropped; str source ("192.168.5.11 · GPS1 :2211").
            w.Write((int)Math.Min(sd.BadChecksum, int.MaxValue));
            w.Write((int)Math.Min(sd.UnknownSentence, int.MaxValue));
            w.Write((int)Math.Min(sd.JoinedLines, int.MaxValue));
            w.Write((int)Math.Min(sd.DroppedBytes, int.MaxValue));
            WriteStr(w, sd.Source);
            // Epochs closed by the next epoch's start with a learned member missing.
            w.Write((int)Math.Min(sd.IncompleteEpochs, int.MaxValue));
        }
        // GPS data lost (append-only): the host's debounced flag, so client and host agree.
        w.Write((byte)(s.GpsLost ? 1 : 0));
        // ISOBUS task controller (append-only, #312): [u8 present] then u8 section control,
        // u8 sections, u8 clients, u32 reported low, u32 reported high.
        var iso = s.Isobus;
        w.Write((byte)(iso != null ? 1 : 0));
        if (iso != null)
        {
            w.Write((byte)(iso.SectionControl ? 1 : 0));
            w.Write((byte)Math.Clamp(iso.Sections, 0, 255));
            w.Write((byte)Math.Clamp(iso.Clients, 0, 255));
            w.Write((uint)(iso.Reported & 0xFFFFFFFF));
            w.Write((uint)(iso.Reported >> 32));
        }
        // Field data card (append-only, #321): [u8 present] then f64 boundary area,
        // actual area, trip area (m²), trip distance (m), work rate of the sections on (ha/h, fork),
        // ground inside the field painted and still to paint (m²), the job's pace (ha/h) and the
        // time left (s), the area selected on the map: inside the field, still to paint (m²) and
        // its time left (s); NaN when not known (fork). The job's work time and its time with a
        // section on are in the frame's tail (below), not here: older pages read this block, and two
        // more doubles in it were read as the fields after it (Sourcery on fork #568).
        var fd = s.FieldData;
        w.Write((byte)(fd != null ? 1 : 0));
        if (fd != null)
        {
            w.Write(fd.BoundaryAreaSqM);
            w.Write(fd.ActualAreaSqM);
            w.Write(fd.TripAreaSqM);
            w.Write(fd.TripDistanceM);
            w.Write(fd.WorkRateHaPerHour);
            w.Write(fd.PaintedInsideSqM);
            w.Write(fd.UnpaintedSqM);
            w.Write(fd.PaceHaPerHour);
            w.Write(fd.TimeLeftSeconds);
            w.Write(fd.SelectionInsideSqM);
            w.Write(fd.SelectionUnpaintedSqM);
            w.Write(fd.SelectionTimeLeftSeconds);
        }
        // Network IO: PGN 100 sent (append-only, #337).
        w.Write((byte)(s.SendCorrectedPosition ? 1 : 0));
        // Network IO: the subnet the scan came from (append-only, #334).
        WriteStr(w, s.ScanReplySubnet);
        // NTRIP session (append-only, NTRIP plan Phase 4): [u8 present] then u8 using fallback,
        // main is back, has fallback, profile per field; u8 state; i32 last error (-1 none);
        // i32 failed attempts; f32 retry s; str notice.
        var ns = s.NtripSession;
        w.Write((byte)(ns != null ? 1 : 0));
        if (ns != null)
        {
            w.Write((byte)(ns.UsingFallback ? 1 : 0));
            w.Write((byte)(ns.MainIsBack ? 1 : 0));
            w.Write((byte)(ns.HasFallback ? 1 : 0));
            w.Write((byte)(ns.ProfilePerField ? 1 : 0));
            w.Write((byte)ns.State);
            w.Write(ns.LastError);
            w.Write(ns.Attempts);
            w.Write((float)ns.RetryInSeconds);
            WriteStr(w, ns.Notice);
            // Append-only: the profile in use ("" for a caster typed in) and the service in use ("MOUNT@host:port").
            WriteStr(w, ns.Profile);
            WriteStr(w, ns.Service);
        }
        // The simulator moves the real steering, a bench test (append-only): u8.
        w.Write((byte)(s.SimDrivesSteering ? 1 : 0));
        // Sprayer readout (append-only): [u8 present] then f32 pressure (bar), f32 flow
        // (L/min), f64 total (L), u8 master, u8 sections, f32 open width (m), u8 alarms,
        // u8 module checks, f32 module rate (L/ha), f32 module target (L/ha), f32 pressure
        // for the target, f32 min and f32 max pressure (bar); NaN = none.
        var sp = s.Sprayer;
        w.Write((byte)(sp != null ? 1 : 0));
        if (sp != null)
        {
            w.Write((float)sp.PressureBar);
            w.Write((float)sp.FlowLpm);
            w.Write(sp.TotalLitres);
            w.Write((byte)(sp.MasterOn ? 1 : 0));
            w.Write((byte)Math.Clamp(sp.Sections, 0, 255));
            w.Write((float)sp.OpenWidthM);
            w.Write((byte)Math.Clamp(sp.Alarms, 0, 255));
            w.Write((byte)(sp.ModuleChecks ? 1 : 0));
            w.Write((float)sp.RateLha);
            w.Write((float)sp.TargetLha);
            w.Write((float)sp.PressureNeededBar);
            w.Write((float)sp.MinPressureBar);
            w.Write((float)sp.MaxPressureBar);
        }
        // Tuning on the line (append-only, fork): [u8 present] then u8 stage, u8 Stanley (0 Pure Pursuit, 1 Stanley:
        // a flag, as every page reads it), u8 values tried, str description, str result, str measurements. "Both ways
        // compared" is in the frame's tail (below), not a bit of this byte: a page from before it read 2 here as
        // Stanley while Pure Pursuit was measured (Sourcery on fork #541).
        var lt = s.LineTune;
        w.Write((byte)(lt != null ? 1 : 0));
        if (lt != null)
        {
            w.Write((byte)lt.Stage);
            w.Write((byte)(lt.Stanley ? 1 : 0));
            w.Write((byte)Math.Clamp(lt.Tried, 0, 255));
            WriteStr(w, lt.Description);
            WriteStr(w, lt.Result);
            WriteStr(w, lt.Measurements);
        }
        // Modules found on two network links (append-only): u8 on two links now, u8 count, then
        // each str module, str link, u8 its kind, str other link, u8 its kind (LinkKind: 0 unknown,
        // 1 cable, 2 Wi-Fi), i32 datagrams not used, u8 on both now.
        w.Write((byte)(s.OnTwoLinks ? 1 : 0));
        var sl = s.SecondLinks;
        int slCount = Math.Min(sl?.Count ?? 0, 255);
        w.Write((byte)slCount);
        for (int i = 0; i < slCount; i++)
        {
            var l = sl![i];
            WriteStr(w, l.Module);
            WriteStr(w, l.LinkA);
            w.Write((byte)l.KindA);
            WriteStr(w, l.LinkB);
            w.Write((byte)l.KindB);
            w.Write((int)Math.Min(l.NotUsed, int.MaxValue));
            w.Write((byte)(l.Now ? 1 : 0));
        }
        // The data quality sensors (append-only, #922): [u8 n][ per sensor: str name, u8 finding
        // (DataFinding: 0 no data, 1 even, 2 gaps, 3 bursts, 4 in order, 5 out of order, 6 at rate,
        // 7 slow, 8 whole, 9 damaged), u8 faulty, f32 rate Hz, f32 nominal Hz (0 = not known; 7: the
        // rate expected), f32 amount (per cent missing, or a count) ].
        var dq = s.DataQuality;
        int dqCount = Math.Min(dq?.Count ?? 0, 255);
        w.Write((byte)dqCount);
        for (int i = 0; i < dqCount; i++)
        {
            WriteStr(w, dq![i].Name);
            w.Write((byte)dq[i].Finding);
            w.Write((byte)(dq[i].Faulty ? 1 : 0));
            w.Write((float)dq[i].RateHz);
            w.Write((float)dq[i].NominalHz);
            w.Write((float)dq[i].Amount);
        }
        // A GPS on a trailed implement (fork only, after the data quality): u8 present, then the fields in
        // ImplementGpsDto's order (bools u8, ints i32, longs as i32, doubles f32, strings str). Its later fields are
        // groups the page reads only when the frame has them (transport.js): a page older than its host stops before
        // them, one newer finds the frame ending before them. Only the frame's tail follows it, so a field added
        // later goes into the tail, never into a new group here (a page that knows the tail would read the group's
        // first byte as the tail's).
        var ig = s.ImplementGps;
        w.Write((byte)(ig != null ? 1 : 0));
        if (ig != null)
        {
            w.Write((byte)(ig.Listening ? 1 : 0));
            WriteStr(w, ig.Error);
            WriteStr(w, ig.Sender);
            WriteStr(w, ig.Sentence);
            w.Write((byte)(ig.Heard ? 1 : 0));
            w.Write((float)ig.RateHz);
            w.Write(ig.FixQuality);
            w.Write(ig.Satellites);
            w.Write((float)ig.AgeS);
            w.Write((byte)(ig.Paired ? 1 : 0));
            w.Write((float)ig.TimeDiffS);
            w.Write((float)ig.ReceiverHeadingDeg);
            w.Write((float)ig.RollRawDeg);
            w.Write((float)ig.RollUsedDeg);
            w.Write((byte)(ig.HasPose ? 1 : 0));
            w.Write((float)ig.AcrossM);
            w.Write((float)ig.AlongM);
            w.Write((float)ig.HeadingDiffDeg);
            w.Write((float)ig.ReceiverHeadingDiffDeg);
            WriteStr(w, ig.Why);
            w.Write((int)Math.Min(ig.Refused, int.MaxValue));
            WriteStr(w, ig.LogFile);
            w.Write((int)Math.Min(ig.LogRows, int.MaxValue));
            w.Write((float)ig.AntennaHeight);
            w.Write((float)ig.AntennaRight);
            w.Write((byte)(ig.RollInvert ? 1 : 0));
            w.Write((float)ig.RollZero);
            w.Write((float)ig.BehindPin);
            w.Write((byte)(ig.Trailed ? 1 : 0));
            w.Write((int)Math.Min(ig.Lost, int.MaxValue));
            w.Write((int)Math.Min(ig.Repeated, int.MaxValue));
            WriteStr(w, ig.OtherSender);
            w.Write((int)Math.Min(ig.FromOthers, int.MaxValue));
            // the board's WORK input and what it does for the sections (ImplementWorkInput, ImplementWorkUse)
            w.Write((byte)ig.WorkInput);
            w.Write((byte)ig.WorkUse);
            // 10 bytes no longer used (u8, f32, f32, u8), written as zeros: the frame's tail follows, and a page from
            // before them, or one left open over an update, reads the tail where it always was
            w.Write((byte)0);
            w.Write(0f);
            w.Write(0f);
            w.Write((byte)0);
        }
        // The frame's tail (fork only): what was added to a part of the frame that older pages already read, where a
        // new byte or a new meaning for an old one would be misread. Always written, in this order, a new field last;
        // the page reads each only when the frame has it.
        // u8: tuning on the line compares both ways (LineTuneDto.BothModes; 0 with no tuning).
        w.Write((byte)(lt is { BothModes: true } ? 1 : 0));
        // f64, f64: the job's work time and its time with a section on, seconds (the field data card's rows;
        // NaN with no field open).
        w.Write(fd?.WorkSeconds ?? double.NaN);
        w.Write(fd?.SectionsOnSeconds ?? double.NaN);
        // u8, f32, f32: the implement's roll zero by turning round (ImplementGpsDto.TurnStep, TurnFirstDeg,
        // TurnSecondsLeft; 0, NaN, 0 with Implement GPS off).
        w.Write((byte)(ig?.TurnStep ?? 0));
        w.Write((float)(ig?.TurnFirstDeg ?? double.NaN));
        w.Write((float)(ig?.TurnSecondsLeft ?? 0));
        // u8, f32, f32, f32: its card's live checks (ImplementGpsDto.TurnChecks) and, once the first way is measured,
        // how far the implement's heading is from the first way's turned round (+ right) and its centre line from the
        // first way's across and along (0, NaN, NaN, NaN with Implement GPS off).
        w.Write((byte)(ig?.TurnChecks ?? 0));
        w.Write((float)(ig?.TurnOffRoundDeg ?? double.NaN));
        w.Write((float)(ig?.TurnApartAcrossM ?? double.NaN));
        w.Write((float)(ig?.TurnApartAlongM ?? double.NaN));
        // u8, f32: where a trailed implement's sections are placed (ImplementGpsDto.SectionsOn bit 0, SectionsByGps bit 1,
        // SectionsWhy bits 2 to 4, SectionsSet bit 5; SectionsAcrossM, + right of the model's; 0, 0 with Implement GPS off).
        w.Write((byte)((ig is { SectionsOn: true } ? 1 : 0) | (ig is { SectionsByGps: true } ? 2 : 0)
            | ((ig?.SectionsWhy ?? 0) & 7) << 2 | (ig is { SectionsSet: true } ? 32 : 0)));
        w.Write((float)(ig?.SectionsAcrossM ?? 0));
        // f32, i32: Smart WAS, the share of its samples kept taken with a section on (NaN with none) and the samples
        // left out because the tractor's path was not straight around them.
        w.Write((float)s.SmartWasSectionOnShare);
        w.Write(s.SmartWasNotStraight);
        // i32: Smart WAS, the samples left out for the GPS fix (fixes turned down for their quality or HDOP, moved by
        // the RTK hold), told apart from a path that was not straight.
        w.Write(s.SmartWasNoFix);
        // u8, i32, f32, f32, i32, u8, f32: the implement's own steer angle in work (SteerTrimDto): bit 0 Smart WAS tells
        // the readings apart by the work switch, bit 1 the ones in work give an angle; the readings in work kept, the
        // angle they give and how sure (0 to 100), the readings left out just after the implement went in or out of
        // work; what the work switch says for the steering now (SteerWork) and the angle added now, degrees.
        var st = s.SteerTrim;
        w.Write((byte)((st is { Splits: true } ? 1 : 0) | (st is { HasValidTrim: true } ? 2 : 0)));
        w.Write(st?.WorkSamples ?? 0);
        w.Write((float)(st?.RecommendedTrimDeg ?? 0));
        w.Write((float)(st?.TrimConfidence ?? 0));
        w.Write(st?.Settling ?? 0);
        w.Write((byte)(st?.WorkNow ?? 0));
        w.Write((float)(st?.AppliedDeg ?? 0));
        // f64, f64: the ground painted and the work since AgOpenWeb was opened, m² and seconds, over every field and job
        // (the field card's Session area and Session work time; NaN with no field open).
        w.Write(fd?.SessionPaintedSqM ?? double.NaN);
        w.Write(fd?.SessionWorkSeconds ?? double.NaN);
        // u8, u8, f32, f32, u8, f32, f32, f32: the tractor's roll zero by turning round for the Tractor Roll Zero card
        // (TractorRollTurnDto: where the run under way was started, its step, the first way's roll as sent, the seconds to
        // go, the checks, the heading from turned round and the rear axle from the first spot, across and along; 0, 0, NaN,
        // 0, 0, NaN, NaN, NaN with none looked at; the place NoService from a host without the service, a rig's own, so
        // the card offers no Start that does nothing: Sourcery on fork #674).
        var tt = s.TractorRollTurn;
        w.Write(tt?.Place ?? TractorRollTurnDto.NoService);
        w.Write((byte)(tt?.Step ?? 0));
        w.Write((float)(tt?.FirstDeg ?? double.NaN));
        w.Write((float)(tt?.SecondsLeft ?? 0));
        w.Write((byte)(tt?.Checks ?? 0));
        w.Write((float)(tt?.OffRoundDeg ?? double.NaN));
        w.Write((float)(tt?.AcrossM ?? double.NaN));
        w.Write((float)(tt?.AlongM ?? double.NaN));
        // u8, f32: the implement GPS's tool is a tow-between one, and its antenna's place behind the cart's hitch (m)
        // (Network IO; 0 and 0 with the implement GPS off).
        w.Write((byte)(ig is { TowBetween: true } ? 1 : 0));
        w.Write((float)(ig?.AntennaBehindHitch ?? 0));
        // u8: the sim bar's "Add realistic roll, pitch and side draft" is ticked (phase 7b).
        w.Write((byte)(s.SimRealistic ? 1 : 0));
        // Steering the tractor for the implement (phase 8): u8 there; then u8 flags, str why not, f32 the error now,
        // f32 the error predicted, f32 the plan's share, f32 the map's trust, f32 the gain learned, f32 the plan's ms,
        // i32 n and n pairs of f32 east, north (the predicted path), f32 the implement's average distance from its line,
        // f32 the roll borrowed for an implement with no roll sensor (last in the frame: a page from before it stops reading before it).
        var ist = s.ImplementSteer;
        w.Write((byte)(ist != null ? 1 : 0));
        if (ist != null)
        {
            w.Write((byte)ist.Flags);
            WriteStr(w, ist.WhyNot);
            w.Write((float)ist.MeasuredErrorM);
            w.Write((float)ist.PredictedErrorM);
            w.Write((float)ist.Confidence);
            w.Write((float)ist.MapTrust);
            w.Write((float)ist.LearnedGain);
            w.Write((float)ist.SolveMs);
            int n = Math.Min(ist.PathE.Length, ist.PathN.Length);
            w.Write(n);
            for (int i = 0; i < n; i++) { w.Write(ist.PathE[i]); w.Write(ist.PathN[i]); }
            w.Write((float)ist.AverageErrorM);
            w.Write((float)ist.BorrowedRollDeg);
        }
        // The implement receiver's own fix for its info card on the top bar (fork only), last in the frame: u8 there
        // (the implement GPS is on), then f64 latitude, f64 longitude, f32 altitude (m), f32 HDOP; NaN while nothing is
        // heard. A page from before it stops reading before it.
        w.Write((byte)(ig != null ? 1 : 0));
        if (ig != null)
        {
            w.Write(ig.Latitude);
            w.Write(ig.Longitude);
            w.Write((float)ig.Altitude);
            w.Write((float)ig.Hdop);
        }
        // f32, f32, f32, u8: the control loop's delivered rate (official #1074; the frame's tail, last): measured Hz,
        // requested Hz, worst tick gap ms (0 = not measured yet), and running but silent.
        w.Write((float)s.ControlLoopHz);
        w.Write((float)s.ControlLoopTargetHz);
        w.Write((float)s.ControlLoopWorstMs);
        w.Write((byte)(s.ControlLoopStalled ? 1 : 0));
        // u8, u32, f32, f32: the installer lock (fork only), after the control loop's fields: its flags, the parts
        // chosen, the seconds until it locks again (NaN while locked) and the seconds to wait after wrong PINs. 0, 0, NaN,
        // 0 from a host without it: nothing locked.
        var il = s.InstallerLock;
        w.Write(il?.Flags ?? (byte)0);
        w.Write(il?.Items ?? 0u);
        w.Write(il?.RelockSeconds ?? float.NaN);
        w.Write(il?.WaitSeconds ?? 0f);
        // f32, u8, u8: the distance to the corrections' base in metres (NaN while not known), whether that base is a
        // virtual one, and whether they come by radio (fork only; the frame's tail, last).
        w.Write((float)(s.BaseDistance?.Metres ?? double.NaN));
        w.Write((byte)(s.BaseDistance is { IsVirtual: true } ? 1 : 0));
        w.Write((byte)(s.BaseDistance is { ByRadio: true } ? 1 : 0));
        return ms.ToArray();
    }

    // Crisp worked-area edge: the vector perimeter as polylines (field-local metres). Bounded
    // by perimeter length. [i32 polylineCount][ per polyline: i32 pointCount, f32 e, f32 n … ].
    public static byte[] EncodeCoverageEdge(IReadOnlyList<IReadOnlyList<AgOpenWeb.Models.Base.Vec2>> polylines)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(CoverageEdge);
        w.Write(polylines.Count);
        foreach (var pl in polylines)
        {
            w.Write(pl.Count);
            foreach (var p in pl) { w.Write((float)p.Easting); w.Write((float)p.Northing); }
        }
        return ms.ToArray();
    }

    // Persisted web-camera view, sent once per connection in the seed so the client
    // restores its last tilt+zoom (issue #35). Pitch is RADIANS, zoom is client
    // pixels-per-metre — the client's own camera space, stored verbatim host-side.
    // Camera follow mode (#176) uses the client's numbering: 0 NorthUp, 1 HeadingUp, 3 Map.
    public static byte[] EncodeViewPrefs(double pitch, double zoom, int cameraMode)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(ViewPrefs);
        w.Write(pitch); // f64
        w.Write(zoom);  // f64
        w.Write((byte)cameraMode);
        return ms.ToArray();
    }

    // Round-trip link-latency reply. Echoes the client's token (its performance.now()
    // timestamp) verbatim so the client computes RTT = now − token on its own clock.
    public static byte[] EncodePong(string token)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Pong);
        WriteStr(w, token);
        return ms.ToArray();
    }

    // Sent once per connection so the client learns its own id (to compare against
    // ControlState.HolderId and know whether it holds actuation authority), then the features
    // this host runs of those that can be switched off (SwitchedFeature bits: the page shows only these).
    /// <summary>
    /// The build this host runs, as the page is told it in the Hello frame: the module version id of this
    /// assembly, which holds the web client (wwwroot is embedded in it) and the wire codec. The build is
    /// deterministic, so the same sources give the same id and any change to the page or a frame gives
    /// another. A page left open while the host is updated (a tab over a restart) reloads when its link
    /// comes back to another build (transport.js), before it reads a frame it does not know (fork only).
    /// </summary>
    public static readonly string BuildId = typeof(WireCodec).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    /// <summary>The Hello frame: the client's id, the switched features the host runs, then the host's
    /// build (<see cref="BuildId"/>, last: a page from before it reads the first two and stops).</summary>
    public static byte[] EncodeHello(string clientId, AgOpenWeb.Models.SwitchedFeature features, string? build = null)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Hello);
        WriteStr(w, clientId);
        w.Write((byte)features);
        WriteStr(w, build ?? BuildId);
        return ms.ToArray();
    }

    public static byte[] EncodeControlState(ControlStateDto s)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(ControlState);
        w.Write((byte)(s.Held ? 1 : 0));
        WriteStr(w, s.HolderId);
        WriteStr(w, s.HolderName);
        return ms.ToArray();
    }

    // reset=true → the client must drop any coverage it has and rebuild from the snapshot that
    // follows (cold start / field reload / cell-size change). reset=false → the grid merely grew
    // (bounds expansion); the client re-anchors its existing coverage and no snapshot follows.
    public static byte[] EncodeCoverageInit(CoverageInitDto c, bool reset)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(CoverageInit);
        w.Write(c.CellSize);         // f64
        w.Write(c.OriginE);          // f64
        w.Write(c.OriginN);          // f64
        w.Write(c.Width);            // i32
        w.Write(c.Height);           // i32
        w.Write(reset);              // u8 (0/1)
        return ms.ToArray();
    }

    /// <summary>No coverage grid any more (field closed): a reset init with an empty grid.
    /// The client drops its raster and perimeter (transport.js / js/core.js onCoverageInit).</summary>
    public static byte[] EncodeCoverageClear() =>
        EncodeCoverageInit(new CoverageInitDto(0, 0, 0, 0, 0), reset: true);

    public static byte[] EncodeCoverageCells(CoverageCellsDto c)
    {
        var cells = c.Cells;
        // [u8 type][i32 intCount][i32 × intCount] — block-copied for speed.
        var buf = new byte[1 + 4 + cells.Length * 4];
        buf[0] = CoverageCells;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 4), cells.Length);
        Buffer.BlockCopy(cells, 0, buf, 5, cells.Length * 4); // int[] → bytes, little-endian
        return buf;
    }

    /// <summary>[u8 type][i32 intCount][i32 × intCount]: (x, y, length, argb) per run, as
    /// <see cref="EncodeCoverageCells"/> lays out its cells.</summary>
    public static byte[] EncodeCoverageRuns(CoverageRunsDto r)
    {
        var runs = r.Runs;
        var buf = new byte[1 + 4 + runs.Length * 4];
        buf[0] = CoverageRuns;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 4), runs.Length);
        Buffer.BlockCopy(runs, 0, buf, 5, runs.Length * 4);
        return buf;
    }

    private static void WritePts(BinaryWriter w, IReadOnlyList<Vec2Dto> pts)
    {
        w.Write(pts.Count);
        foreach (var p in pts) { w.Write((float)p.E); w.Write((float)p.N); }
    }

    private static void WriteOptPts(BinaryWriter w, IReadOnlyList<Vec2Dto>? pts)
    {
        if (pts is null) { w.Write((byte)0); return; }
        w.Write((byte)1);
        WritePts(w, pts);
    }

    // Encoded into a buffer that is not left behind: the App Info frame carries the last 200 log lines and is sent
    // again at every line logged, and an array for each string was a third of what one line cost.
    private static void WriteStr(BinaryWriter w, string? s)
    {
        s ??= "";
        int most = Encoding.UTF8.GetMaxByteCount(s.Length);
        byte[]? rented = most > 512 ? ArrayPool<byte>.Shared.Rent(most) : null;
        Span<byte> buffer = rented ?? stackalloc byte[512];
        int length = Encoding.UTF8.GetBytes(s, buffer);
        w.Write(length);             // i32 byte length
        w.Write(buffer[..length]);
        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
    }
}
