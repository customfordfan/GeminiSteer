// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Logging;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Logging;

/// <summary>What the operator was told reaches the log, for a bug report (fork only): a tester's
/// report of an RTK drop could not say whether "RTK lost" was shown or the alarm heard.</summary>
[TestFixture]
public class OperatorMessageLogTests
{
    private sealed class LinesLogger : ILogger
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private static (OperatorMessageLog log, LinesLogger lines, Action<long> advance) Make()
    {
        var lines = new LinesLogger();
        long now = 1_000_000;
        var log = new OperatorMessageLog(lines) { NowMs = () => now };
        return (log, lines, ms => now += ms);
    }

    [Test]
    public void A_toast_an_alarm_and_a_module_message_are_written()
    {
        var (log, lines, _) = Make();

        log.Toast("RTK lost: the 0.3 m jump of the position is taken out and the line held for up to 3 min");
        log.Sound(SoundEffect.RtkLost);
        log.ModuleMessage("Keya current kickout (9.1 A, limit 8.0 A)", warning: true);

        Assert.That(lines.Lines, Is.EqualTo(new[]
        {
            "[Screen] Toast: RTK lost: the 0.3 m jump of the position is taken out and the line held for up to 3 min",
            "[Screen] Sound: RtkLost",
            "[Screen] Module warning: Keya current kickout (9.1 A, limit 8.0 A)",
        }));
    }

    [Test]
    public void Routine_clicks_are_left_out()
    {
        var (log, lines, _) = Make();

        foreach (var routine in new[] { SoundEffect.SectionOn, SoundEffect.SectionOff, SoundEffect.HydraulicLiftUp,
                     SoundEffect.HydraulicLiftDown, SoundEffect.AutoSteerOn, SoundEffect.AutoSteerOff })
            log.Sound(routine);

        Assert.That(lines.Lines, Is.Empty);
    }

    [Test]
    public void The_same_line_again_within_the_window_is_written_once()
    {
        var (log, lines, advance) = Make();

        for (int i = 0; i < 20; i++) { log.ModuleMessage("XIAO silent", warning: false); advance(1000); }
        Assert.That(lines.Lines, Has.Count.EqualTo(1), "a message every second for 20 s");

        advance(OperatorMessageLog.RepeatWindowMs);
        log.ModuleMessage("XIAO silent", warning: false);
        Assert.That(lines.Lines, Has.Count.EqualTo(2), "after the window it is written again");

        log.Toast("Another message");
        Assert.That(lines.Lines, Has.Count.EqualTo(3), "another line is not held back");
    }

    [Test]
    public void A_line_break_in_a_message_stays_on_one_line_of_the_log()
    {
        var (log, lines, _) = Make();

        log.Toast("first\n[12:00:00.000] [Warning] Fake: second");

        Assert.That(lines.Lines, Has.Count.EqualTo(1));
        Assert.That(lines.Lines[0], Does.Not.Contain("\n"));
        Assert.That(lines.Lines[0], Does.Contain("first\\n[12:00:00.000]"));
    }

    [Test]
    public void Sent_with_no_screen_connected_says_so_and_does_not_hold_back_the_one_shown_after()
    {
        // It read as shown, and the same message on a screen that connected a second later was then left out as a
        // repeat (Sourcery on fork #282).
        var (log, lines, _) = Make();

        log.Toast("RTK lost", screenConnected: false);
        log.Sound(SoundEffect.RtkLost, screenConnected: false);
        log.ModuleMessage("XIAO silent", warning: false, screenConnected: false);
        log.Toast("RTK lost");

        Assert.That(lines.Lines, Is.EqualTo(new[]
        {
            "[Screen] No screen connected: Toast: RTK lost",
            "[Screen] No screen connected: Sound: RtkLost",
            "[Screen] No screen connected: Module message: XIAO silent",
            "[Screen] Toast: RTK lost",
        }));
    }

    [Test]
    public void A_refusal_toast_and_a_dialog_answer_with_its_title_are_written()
    {
        // The toast a screen without control is given had no line, and two dialogs answered with the same button
        // were two lines "Dialog answered: OK", the second left out as a repeat (Sourcery on fork #282).
        var (log, lines, _) = Make();

        log.RefusalToast("This screen is view only: another screen has control");
        log.DialogAnswer("No field", "OK");
        log.DialogAnswer("No job", "OK");

        Assert.That(lines.Lines, Is.EqualTo(new[]
        {
            "[Screen] Toast on a screen without control: This screen is view only: another screen has control",
            "[Screen] Dialog answered: No field: OK",
            "[Screen] Dialog answered: No job: OK",
        }));
    }

    private sealed class ThrowingLogger : ILogger
    {
        public bool Throw = true;
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (Throw) throw new System.IO.IOException("disk full");
            Lines.Add(formatter(state, exception));
        }
    }

    [Test]
    public void A_log_that_throws_never_stops_the_operator_being_told_and_the_line_is_tried_again()
    {
        // It is written before the toast, the sound or the dialog goes out: a throw there kept the operator from
        // being told (Sourcery on fork #282).
        var logger = new ThrowingLogger();
        long now = 1_000_000;
        var log = new OperatorMessageLog(logger) { NowMs = () => now };

        Assert.DoesNotThrow(() => log.Toast("RTK lost"));
        logger.Throw = false;
        now += 1000;
        log.Toast("RTK lost");

        Assert.That(logger.Lines, Is.EqualTo(new[] { "[Screen] Toast: RTK lost" }), "not kept as written when it was not");
    }

    [Test]
    public void A_listener_that_throws_never_stops_the_operator_being_told()
    {
        var (log, lines, _) = Make();
        log.Told += _ => throw new InvalidOperationException("hand tests");

        Assert.DoesNotThrow(() => log.Toast("RTK lost"));
        Assert.That(lines.Lines, Is.EqualTo(new[] { "[Screen] Toast: RTK lost" }));
    }

    [Test]
    public void A_terminal_escape_in_a_message_is_written_as_its_number()
    {
        // ESC and the C1 controls move the cursor or wipe lines when the log is read in a terminal (Sourcery on
        // fork #310); a tab is written as \t.
        Assert.Multiple(() =>
        {
            Assert.That(OperatorMessageLog.OneLine("a\u001B[2Jb"), Is.EqualTo("a\\u001B[2Jb"));
            Assert.That(OperatorMessageLog.OneLine("a\u009B2Jb"), Is.EqualTo("a\\u009B2Jb"));
            Assert.That(OperatorMessageLog.OneLine("a\tb\r\nc"), Is.EqualTo("a\\tb\\r\\nc"));
            Assert.That(OperatorMessageLog.OneLine("Pass 12 ‹ 30 cm"), Is.EqualTo("Pass 12 ‹ 30 cm"), "text as it is");
        });
    }

    [Test]
    public void Without_a_logger_nothing_happens()
    {
        var log = new OperatorMessageLog(null);
        Assert.DoesNotThrow(() => { log.Toast("x"); log.Sound(SoundEffect.RtkLost); log.Dialog("t", "m"); });
    }

    [Test]
    public void Each_line_written_is_also_told_with_or_without_a_log_for_the_hand_tests()
    {
        var (log, lines, advance) = Make();
        var told = new List<string>();
        log.Told += told.Add;

        log.Toast("AutoSteer off: end of the pass and no U-turn here. Turn by hand.");
        log.Toast("AutoSteer off: end of the pass and no U-turn here. Turn by hand.");
        log.Sound(SoundEffect.SectionOn);
        advance(OperatorMessageLog.RepeatWindowMs);
        log.Toast("AutoSteer off: end of the pass and no U-turn here. Turn by hand.");

        Assert.That(told, Is.EqualTo(new[]
        {
            "Toast: AutoSteer off: end of the pass and no U-turn here. Turn by hand.",
            "Toast: AutoSteer off: end of the pass and no U-turn here. Turn by hand.",
        }), "as the log has them: a repeat within the window and a routine click left out");
        Assert.That(lines.Lines, Has.Count.EqualTo(2));

        long now = 0;
        var noLog = new OperatorMessageLog(null) { NowMs = () => now };
        var heard = new List<string>();
        noLog.Told += heard.Add;
        noLog.Dialog("Exit", "Close the field?");
        Assert.That(heard, Is.EqualTo(new[] { "Dialog: Exit - Close the field?" }));
    }

    [Test]
    public void A_planner_toast_with_values_is_written_as_its_English_words()
    {
        // The planner's messages (official 2.5b) reach the toast as templates and values joined by control
        // characters, for the page to translate; the log is read by people, so it has the words the operator saw.
        var (log, lines, _) = Make();
        var wire = AgOpenWeb.Models.OperatorText.Say("No U-turn: it needs {length}.",
                AgOpenWeb.Models.OperatorText.Metres("length", 412))
            .ThenSay("Take over manually.").Wire;

        log.Toast(wire);
        log.RefusalToast(wire);

        Assert.That(lines.Lines, Is.EqualTo(new[]
        {
            "[Screen] Toast: No U-turn: it needs 412 m. Take over manually.",
            "[Screen] Toast on a screen without control: No U-turn: it needs 412 m. Take over manually.",
        }));
    }
}
