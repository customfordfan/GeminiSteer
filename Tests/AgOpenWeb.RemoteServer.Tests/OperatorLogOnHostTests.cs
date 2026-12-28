// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Logging;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// What the host sends the screens is in the log as it goes, and says when no screen was there to show it (Sourcery
/// on fork #282: a toast with no screen read as shown, and the toast a screen without control is given had no line).
/// Fork only.
/// </summary>
[TestFixture]
public class OperatorLogOnHostTests
{
    private sealed class LinesLogger : ILogger
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    [Test]
    public void Sent_before_any_screen_is_connected_says_so()
    {
        var lines = new LinesLogger();
        var host = new RemoteServerHost { OperatorLog = new OperatorMessageLog(lines) };

        host.ShowToast("RTK lost");
        host.PlaySound(SoundEffect.RtkLost);
        host.ShowHardwareMessage("Keya current kickout", 5, warning: true);

        Assert.That(lines.Lines, Is.EqualTo(new[]
        {
            "[Screen] No screen connected: Toast: RTK lost",
            "[Screen] No screen connected: Sound: RtkLost",
            "[Screen] No screen connected: Module warning: Keya current kickout",
        }));
    }

    [Test]
    public void The_toast_for_a_screen_without_control_is_written()
    {
        var lines = new LinesLogger();
        var host = new RemoteServerHost { OperatorLog = new OperatorMessageLog(lines) };

        Assert.Multiple(() =>
        {
            Assert.That(host.RefusalFor(controlHeldElsewhere: true),
                Is.EqualTo("This screen is view only: another screen has control"));
            Assert.That(host.RefusalFor(controlHeldElsewhere: false),
                Is.EqualTo("This screen has no control: nothing was changed"));
            Assert.That(lines.Lines, Is.EqualTo(new[]
            {
                "[Screen] Toast on a screen without control: This screen is view only: another screen has control",
                "[Screen] Toast on a screen without control: This screen has no control: nothing was changed",
            }));
        });
    }
}
