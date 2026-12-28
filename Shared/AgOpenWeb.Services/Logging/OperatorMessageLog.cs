// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Logging;

/// <summary>
/// What the app told the operator, written to the log so a bug report's <c>logs.txt</c> has it:
/// each notification the host sent to the screens (a toast), each alarm sound, each message from
/// a module (PGN 221) and each of the host's confirmation and error dialogs with the answer given,
/// as a line starting <c>[Screen]</c>. Without it, whoever reads a report can't tell whether the
/// operator saw "RTK lost" or heard the alarm. A notice the page gives on its own (a value refused
/// as it is typed) and the panels opened from the menus are not in it. One sent while no screen was
/// connected says so. The same line again within <see cref="RepeatWindowMs"/> is left out, so a
/// message repeated every second does not push the rest of the log out of its 2000 lines. Writing
/// it is best-effort: a log that throws never stops the operator being told. Fork only.
/// </summary>
public sealed class OperatorMessageLog
{
    /// <summary>The same line again within this time is not written again.</summary>
    public const long RepeatWindowMs = 30_000;

    private readonly ILogger? _logger;
    private readonly Dictionary<string, long> _lastWritten = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public OperatorMessageLog(ILogger? logger) => _logger = logger;

    /// <summary>
    /// Each line as it is written (the same line again within the window is not), with or without a log: the guided
    /// hand tests note what the operator was told during a test (fork only). Raised on the thread that told the
    /// operator; a handler posts to its own thread.
    /// </summary>
    public event Action<string>? Told;

    /// <summary>The clock for the repeat window; tests set it.</summary>
    internal Func<long> NowMs { get; set; } = () => Environment.TickCount64;

    /// <summary>A notification sent to the screens; <paramref name="screenConnected"/> false: none was there to show it.
    /// A message with values (<see cref="AgOpenWeb.Models.OperatorText"/>: the planner's, its sentences and values
    /// joined by control characters for the page to translate) is written as its English words, as the operator reads
    /// it, not as the escaped wire.</summary>
    public void Toast(string message, bool screenConnected = true) =>
        Write(NoScreen(screenConnected) + "Toast: " + OneLine(AgOpenWeb.Models.OperatorText.English(message)));

    /// <summary>The notification sent only to a screen whose command was dropped because it does not hold control.</summary>
    public void RefusalToast(string message) =>
        Write("Toast on a screen without control: " + OneLine(AgOpenWeb.Models.OperatorText.English(message)));

    /// <summary>A sound played on the operator's screen. The section and hydraulic lift clicks
    /// and AutoSteer's on and off sounds are left out: they come many times a minute and the log
    /// already says what made them.</summary>
    public void Sound(SoundEffect effect, bool screenConnected = true)
    {
        if (!IsAlarm(effect)) return;
        Write(NoScreen(screenConnected) + "Sound: " + effect);
    }

    /// <summary>A module's own message shown on the screen (PGN 221).</summary>
    public void ModuleMessage(string text, bool warning, bool screenConnected = true) =>
        Write(NoScreen(screenConnected) + (warning ? "Module warning: " : "Module message: ") + OneLine(text));

    /// <summary>A dialog put in front of the operator.</summary>
    public void Dialog(string title, string message) =>
        Write("Dialog: " + OneLine(title) + " - " + OneLine(message));

    /// <summary>The operator's answer to a dialog: its title and the button's caption, so answers to two dialogs
    /// with the same button are two lines.</summary>
    public void DialogAnswer(string title, string answer) =>
        Write("Dialog answered: " + OneLine(title) + ": " + OneLine(answer));

    private static string NoScreen(bool screenConnected) => screenConnected ? "" : "No screen connected: ";

    /// <summary>The sounds worth a line: alarms and warnings, not routine clicks.</summary>
    public static bool IsAlarm(SoundEffect effect) => effect switch
    {
        SoundEffect.SectionOn or SoundEffect.SectionOff => false,
        SoundEffect.HydraulicLiftUp or SoundEffect.HydraulicLiftDown => false,
        SoundEffect.AutoSteerOn or SoundEffect.AutoSteerOff => false,
        _ => true,
    };

    /// <summary>
    /// A text as one line of the log: a line break in it would start a line of its own in a bug
    /// report's logs.txt, which then reads as something the app wrote, and a terminal's escape
    /// (ESC, or a C1 control) would move the cursor or wipe lines when the log is read in one. CR, LF
    /// and tab are written as \r, \n and \t, every other control character as \u and its number.
    /// </summary>
    public static string OneLine(string text)
    {
        int first = 0;
        while (first < text.Length && !char.IsControl(text[first])) first++;
        if (first == text.Length) return text;
        var sb = new System.Text.StringBuilder(text.Length + 16).Append(text, 0, first);
        for (int i = first; i < text.Length; i++)
        {
            char c = text[i];
            if (!char.IsControl(c)) sb.Append(c);
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\t') sb.Append("\\t");
            else sb.Append("\\u").Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private void Write(string line)
    {
        if (_logger is null && Told is null) return;
        long now = NowMs();
        lock (_gate)
        {
            if (_lastWritten.TryGetValue(line, out long last) && now - last < RepeatWindowMs) return;
            _lastWritten[line] = now;
            if (_lastWritten.Count > 200) Forget(now);
        }
        // Best-effort: this runs before the toast, the sound or the dialog goes out, and a log that throws must not
        // keep the operator from being told. A line not written is not kept as written, so it is tried again.
        try
        {
            _logger?.LogInformation("[Screen] {Line}", line);
        }
        catch (Exception)
        {
            lock (_gate)
                if (_lastWritten.TryGetValue(line, out long at) && at == now) _lastWritten.Remove(line);
            return;
        }
        try
        {
            Told?.Invoke(line);
        }
        catch (Exception)
        {
            // A listener's fault (the hand tests note the line) is its own; the operator is still told.
        }
    }

    /// <summary>Lets go of lines older than the window, so the table stays small.</summary>
    private void Forget(long now)
    {
        var old = new List<string>();
        foreach (var (line, at) in _lastWritten)
            if (now - at >= RepeatWindowMs) old.Add(line);
        foreach (var line in old) _lastWritten.Remove(line);
    }
}
